Shader "AgaViewer/Alice_Toon_01_Alpha"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _BaseColor ("Base Color", Color) = (1,1,1,1)
        _AmbientColor ("Ambient Color", Color) = (1,1,1,1)
        _AmbientLight ("Ambient Light", Color) = (0,0,0,1)
        _RimColor ("Rim Color", Color) = (0.235,0.235,0.235,1)
        _EmissionColor ("Emission Color", Color) = (0,0,0,1)
        _Cutoff ("Cutoff", Range(0,1)) = 1
        _Alpha ("Alpha", Range(0,1)) = 1
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent+1" "IgnoreProjector"="True" }

        Pass
        {
            Cull Off
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _BaseColor;
            float4 _AmbientColor;
            float4 _EmissionColor;
            float _Cutoff;
            float _Alpha;
            float4 _AgaAmbientColor;
            float4 _AgaAmbientLight;
            float _AgaGlobalLightBoost;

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
                float3 ambCol = _AmbientColor.rgb;
                if (dot(ambCol, float3(1,1,1)) < 0.01) ambCol = float3(1,1,1);
                if (_AgaAmbientColor.a > 0.001) ambCol *= _AgaAmbientColor.rgb;
                float3 col = tex.rgb * _BaseColor.rgb * ambCol + _EmissionColor.rgb + _AgaAmbientLight.rgb;
                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                float a = tex.a * _BaseColor.a * _Alpha * _Cutoff;
                if (a < 0.01) discard;
                return fixed4(col * boost, a);
            }
            ENDCG
        }
    }
}
