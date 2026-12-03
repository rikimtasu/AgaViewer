Shader "AgaViewer/Alice_Toon_Line_01_Matcap_Home"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _Matcap ("Matcap", 2D) = "gray" {}
        _BaseColor ("Base Color", Color) = (1,1,1,1)
        _LineColor ("Line Color", Color) = (0.15,0.12,0.12,1)
        _AmbientColor ("Ambient Color", Color) = (1,1,1,1)
        _AmbientLight ("Ambient Light", Color) = (0,0,0,1)
        _RimColor ("Rim Color", Color) = (0.235,0.235,0.235,1)
        _EmissionColor ("Emission Color", Color) = (0,0,0,1)
        _Cutoff ("Cutoff", Range(0,1)) = 1
        _Ignore_Outline ("Ignore Outline", Float) = 0
        _OutlineWidth ("Outline Width", Float) = 0.0018
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "IgnoreProjector"="True" }

        Pass
        {
            Name "TOON_MATCAP_MAIN"
            Tags { "LightMode"="ForwardBase" }
            Cull Back
            ZWrite On
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fwdbase
            #include "UnityCG.cginc"
            #include "AutoLight.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _Matcap;
            float4 _BaseColor;
            float4 _AmbientColor;
            float4 _AmbientLight;
            float4 _RimColor;
            float4 _EmissionColor;
            float _Cutoff;
            float4 _AgaAmbientColor;
            float4 _AgaAmbientLight;
            float4 _AgaRimTint;
            float _AgaRimScale;
            float _AgaGlobalLightBoost;
            float _AgaForceOpaque;
            float _AgaStyleMode;
            float4 _AgaLightDir;
            float _AgaGakuShadowStrength;
            float _AgaGakuRimStrength;
            float _AgaGakuSssWarmth;
            float _AgaGakuShadowSoftness;
            float _AgaGakuShadowOffset;
            float _AgaCastShadowStrength;
            float _AgaSelfShadowEnabled;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
                float4 color  : COLOR;
            };

            struct v2f
            {
                float4 pos         : SV_POSITION;
                float2 uv          : TEXCOORD0;
                float2 matcapUV    : TEXCOORD1;
                float3 viewDir     : TEXCOORD2;
                float3 worldNormal : TEXCOORD3;
                float3 worldPos    : TEXCOORD4;
                UNITY_SHADOW_COORDS(5)
                float4 color       : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                float4 worldPos = mul(unity_ObjectToWorld, v.vertex);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.viewDir = _WorldSpaceCameraPos.xyz - worldPos.xyz;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                float3 viewNormal = normalize(mul((float3x3)UNITY_MATRIX_V, o.worldNormal));
                o.matcapUV = viewNormal.xy * 0.5 + 0.5;
                o.worldPos = worldPos.xyz;
                o.color = v.color;
                UNITY_TRANSFER_SHADOW(o, v.uv);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float3 V = normalize(i.viewDir);
                float3 N = normalize(i.worldNormal);

                float ndotv = abs(dot(V, N)) * 4.8;
                float rimFactor = min(pow(max(ndotv, 1e-4), 1.3), 1.0);

                fixed4 tex = tex2D(_MainTex, i.uv);
                fixed4 mc = tex2D(_Matcap, i.matcapUV);

                float3 baseCol = tex.rgb * _BaseColor.rgb;
                float3 ambCol = _AmbientColor.rgb;
                if (dot(ambCol, float3(1,1,1)) < 0.01) ambCol = float3(1,1,1);
                if (_AgaAmbientColor.a > 0.001) ambCol *= _AgaAmbientColor.rgb;

                float rimScale = (_AgaRimScale > -0.001) ? _AgaRimScale : 1.0;
                float3 rimTint = (_AgaRimTint.a > 0.001) ? _AgaRimTint.rgb : float3(1,1,1);
                float3 rimCol = _RimColor.rgb * rimTint * rimScale;

                // Metallic/glossy matcap blend (weighted by tex alpha or subtle overlay)
                float3 matcapTinted = baseCol * lerp(float3(1,1,1), mc.rgb * 1.6, 0.55);
                float3 ambBase = matcapTinted * ambCol;
                float3 rimmed = lerp(ambBase + rimCol, ambBase, rimFactor);
                float3 litCol = lerp(ambBase, rimmed, i.color.g) + _AmbientLight.rgb + _AgaAmbientLight.rgb;
                float3 col = lerp(matcapTinted + _EmissionColor.rgb, litCol, i.color.a);

                if (_AgaStyleMode > 0.5)
                {
                    float3 gakuBase = ambBase;
                    float3 camUp = UNITY_MATRIX_V[1].xyz;
                    float3 viewSide = normalize(cross(V, camUp));
                    float3 viewUp = normalize(cross(viewSide, V));
                    float3x3 worldToMatcap = float3x3(viewSide, viewUp, V);
                    float3 normalMatS = mul(worldToMatcap, N);

                    float3 matcapLight = normalize(float3(0.34, 0.57, 0.74));
                    float3 worldL = (dot(_AgaLightDir.xyz, _AgaLightDir.xyz) > 0.001)
                        ? normalize(_AgaLightDir.xyz)
                        : matcapLight;
                    float worldNoL = dot(N, worldL);
                    float NoL = lerp(dot(normalMatS, matcapLight), worldNoL, 0.35);

                    float baseLighting = saturate(NoL * 0.5 + 0.5 - _AgaGakuShadowOffset);
                    float fw = fwidth(baseLighting) * 1.5;
                    float userSoft = (_AgaGakuShadowSoftness > 0.001) ? _AgaGakuShadowSoftness : 0.28;
                    float halfW = max(userSoft * 0.50, fw);
                    float rampShadow = 1.0 - smoothstep(0.45 - halfW, 0.45 + halfW, baseLighting);
                    float castSelf = 0.0;
                    if (_AgaCastShadowStrength > 0.001 && _AgaSelfShadowEnabled > 0.5)
                    {
                        float shadowAtten = UNITY_SHADOW_ATTENUATION(i, i.worldPos);
                        float litFront = smoothstep(-0.10, 0.25, worldNoL);
                        castSelf = (1.0 - shadowAtten) * saturate(_AgaCastShadowStrength) * litFront * 0.75;
                    }
                    float combinedShadow = max(rampShadow, castSelf);
                    float3 ramped = lerp(gakuBase, gakuBase * float3(0.75, 0.78, 0.89), combinedShadow * saturate(_AgaGakuShadowStrength));

                    float3 H = normalize(matcapLight + float3(0.0, 0.0, 1.0));
                    float NoH = saturate(dot(normalMatS, H));
                    float LoH = saturate(dot(matcapLight, H));
                    float r2 = 0.14;
                    float dDenom = NoH * NoH * (r2 - 1.0) + 1.00001;
                    float ggx = r2 / ((dDenom * dDenom) * max(0.1, LoH * LoH) * 3.5);
                    float3 specular = float3(0.06, 0.06, 0.07) * min(ggx, 2.5) * (1.0 - combinedShadow);

                    float3 normalVS = normalize(mul((float3x3)UNITY_MATRIX_V, N));
                    float rimRaw = saturate(1.0 - dot(normalVS, normalize(float3(-0.40, -0.26, 0.87))));
                    float3 rimColGaku = ramped * (pow(rimRaw, 8.5) * saturate(_AgaGakuRimStrength) * 0.45);

                    float3 gakuFinal = ramped * 0.96 + specular + rimColGaku + _AmbientLight.rgb + _AgaAmbientLight.rgb;
                    col = lerp(matcapTinted + _EmissionColor.rgb, gakuFinal, i.color.a);
                }

                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                float outAlpha = (_AgaForceOpaque > 0.5) ? 1.0 : saturate(_Cutoff);

                return fixed4(col * boost, outAlpha);
            }
            ENDCG
        }

        Pass
        {
            Name "TOON_MATCAP_OUTLINE"
            Tags { "LightMode"="Always" }
            Cull Front
            ZWrite On
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _BaseColor;
            float4 _LineColor;
            float _Ignore_Outline;
            float _OutlineWidth;
            float _Cutoff;
            float _AgaForceOpaque;
            float _AgaGlobalOutlineScale;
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
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
                float mask : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float globalScale = (_AgaGlobalOutlineScale > -0.001) ? _AgaGlobalOutlineScale : 1.0;
                float rMask = v.color.r;
                bool drawLine = (_Ignore_Outline < 0.5) && (rMask > 0.02) && (globalScale > 0.001);
                float3 worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                if (drawLine)
                {
                    float3 worldNormal = UnityObjectToWorldNormal(v.normal);
                    float camDist = distance(_WorldSpaceCameraPos.xyz, worldPos);
                    float styleWidthMul = (_AgaStyleMode > 0.5) ? 0.72 : 1.0;
                    worldPos += worldNormal * (_OutlineWidth * rMask * globalScale * styleWidthMul * clamp(camDist * 0.42, 0.35, 1.9));
                }
                o.pos = UnityWorldToClipPos(worldPos);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.mask = drawLine ? rMask : 0.0;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                if (i.mask <= 0.02) discard;
                fixed4 tex = tex2D(_MainTex, i.uv);
                float3 baseRgb = tex.rgb * _BaseColor.rgb;
                float3 lineCol = (_AgaStyleMode > 0.5)
                    ? baseRgb * float3(0.46, 0.38, 0.42)
                    : lerp(baseRgb * 0.35, _LineColor.rgb, 0.40);
                float outAlpha = (_AgaForceOpaque > 0.5) ? 1.0 : saturate(_Cutoff);
                return fixed4(lineCol, outAlpha);
            }
            ENDCG
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }
            ZWrite On
            ZTest LEqual
            Cull Back

            CGPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"

            struct v2fShadow
            {
                V2F_SHADOW_CASTER;
            };

            v2fShadow vertShadow(appdata_base v)
            {
                v2fShadow o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 fragShadow(v2fShadow i) : SV_Target
            {
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    FallBack "AgaViewer/Alice_Toon_Line_01_Home"
}
