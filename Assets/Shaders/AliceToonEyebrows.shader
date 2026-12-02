Shader "AgaViewer/Alice_Toon_Line_01_Eyebrows"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _BaseColor ("Base Color", Color) = (1,1,1,1)
        _LineColor ("Line Color", Color) = (0.23,0.23,0.23,1)
        _AmbientColor ("Ambient Color", Color) = (1,1,1,1)
        _AmbientLight ("Ambient Light", Color) = (0,0,0,1)
        _EmissionColor ("Emission Color", Color) = (0,0,0,1)
        _FrontFaceA ("Front Face Alpha", Range(0,1)) = 0.6
        _FrontEdgeA ("Front Edge Alpha", Range(0,1)) = 0.2
        _Cutoff ("Cutoff", Range(0,1)) = 1
        _ZOffset ("Z Offset", Float) = 0.05
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent+5" "IgnoreProjector"="True" }

        // Pass 1: Normal eyebrows/eyelashes when unoccluded by hair (opaque depth test)
        Pass
        {
            Name "EYEBROWS_NORMAL"
            Cull Back
            ZWrite On
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _BaseColor;
            float4 _AmbientColor;
            float4 _AmbientLight;
            float4 _EmissionColor;
            float _Cutoff;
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
                float3 baseCol = tex.rgb * _BaseColor.rgb;
                float3 unlitCol = baseCol + _EmissionColor.rgb;
                float3 litCol = baseCol * ambCol + _AmbientLight.rgb + _AgaAmbientLight.rgb;
                float3 col = lerp(unlitCol, litCol, i.color.a);
                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                return fixed4(col * boost, saturate(_Cutoff));
            }
            ENDCG
        }

        // Pass 2: Anime "eyebrows softly visible through hair bangs" (ported directly from AGA Prog[3])
        Pass
        {
            Name "EYEBROWS_THROUGH_HAIR"
            Cull Back
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _BaseColor;
            float4 _AmbientColor;
            float4 _AmbientLight;
            float4 _EmissionColor;
            float _FrontFaceA;
            float _Cutoff;
            float _ZOffset;
            float4 _AgaAmbientColor;
            float4 _AgaAmbientLight;
            float _AgaGlobalLightBoost;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
                float4 color  : COLOR;
            };

            struct v2f
            {
                float4 pos       : SV_POSITION;
                float2 uv        : TEXCOORD0;
                float4 color     : COLOR;
                float  frontFade : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float objScale = length(unity_ObjectToWorld._m00_m10_m20);
                float4 worldPos = mul(unity_ObjectToWorld, v.vertex);
                float3 viewDir = normalize(_WorldSpaceCameraPos.xyz - worldPos.xyz);

                // Pull eyebrow slightly toward camera by _ZOffset * objScale (exact AGA trick)
                float3 offsetWorld = worldPos.xyz + viewDir * (_ZOffset * objScale);
                o.pos = UnityWorldToClipPos(offsetWorld);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.color = v.color;

                // Fade out smoothly at steep side angles (matches AGA's cubic fade curve)
                float3 worldN = normalize(UnityObjectToWorldNormal(v.normal));
                float facing = saturate((dot(worldN, viewDir) - 0.30) * 1.42857);
                o.frontFade = facing * facing * facing;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float a = _FrontFaceA * _Cutoff * i.frontFade;
                if (a < 0.01) discard;

                fixed4 tex = tex2D(_MainTex, i.uv);
                float3 ambCol = _AmbientColor.rgb;
                if (dot(ambCol, float3(1,1,1)) < 0.01) ambCol = float3(1,1,1);
                if (_AgaAmbientColor.a > 0.001) ambCol *= _AgaAmbientColor.rgb;
                float3 baseCol = tex.rgb * _BaseColor.rgb;
                float3 unlitCol = baseCol + _EmissionColor.rgb;
                float3 litCol = baseCol * ambCol + _AmbientLight.rgb + _AgaAmbientLight.rgb;
                float3 col = lerp(unlitCol, litCol, i.color.a);
                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                return fixed4(col * boost, saturate(a));
            }
            ENDCG
        }
    }
    FallBack "AgaViewer/Alice_Toon_Line_01_Home"
}
