Shader "AgaViewer/Alice_Map_01"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        _BaseColor ("Base Color", Color) = (1,1,1,1)
        _AmbientColor ("Ambient Color", Color) = (1,1,1,1)
        _EmissionColor ("Emission Color", Color) = (0,0,0,1)
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Back
            ZWrite On

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fwdbase
            #include "UnityCG.cginc"
            #include "AutoLight.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _Color;
            float4 _BaseColor;
            float4 _AmbientColor;
            float4 _EmissionColor;
            float _AgaCastShadowStrength;
            float _AgaStyleMode;
            float4 _AgaLightDir;
            float _AgaGakuShadowStrength;
            float _AgaGakuRimStrength;
            float _AgaActressCount;
            float4 _AgaActressPos[6];
            float4 _AgaStageLightTint;
            float _AgaStageExposure;
            float _PhotoLightCount;
            float _PhotoSceneLightDim;
            float4 _PhotoLightPosRange[8];
            float4 _PhotoLightColorInt[8];
            float4 _PhotoLightDirSpot[8];

            float3 EvaluatePhotoLightsMap(float3 worldPos, float3 N, float3 albedo)
            {
                if (_PhotoLightCount < 0.5) return float3(0, 0, 0);
                int cnt = (int)min(_PhotoLightCount, 8.0);
                float3 acc = float3(0, 0, 0);
                for (int k = 0; k < 8; k++)
                {
                    if (k >= cnt) break;
                    float3 lPos = _PhotoLightPosRange[k].xyz;
                    float lRange = max(_PhotoLightPosRange[k].w, 0.25);
                    float3 toL = lPos - worldPos;
                    float dist = length(toL);
                    if (dist >= lRange) continue;
                    float3 L = toL / max(dist, 1e-4);
                    float normD = dist / lRange;
                    float atten = saturate(1.0 - normD * normD);
                    atten *= atten;

                    float4 ds = _PhotoLightDirSpot[k];
                    if (ds.w > -1.5)
                    {
                        float spotDot = dot(-L, normalize(ds.xyz));
                        atten *= smoothstep(ds.w, min(0.999, ds.w + 0.14), spotDot);
                    }

                    float ndl = saturate(dot(N, L) * 0.70 + 0.30);
                    float3 lCol = _PhotoLightColorInt[k].rgb * _PhotoLightColorInt[k].a;
                    acc += albedo * lCol * (ndl * atten * 0.75);
                }
                return acc;
            }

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
                float3 wn       : TEXCOORD1;
                float3 worldPos : TEXCOORD2;
                UNITY_SHADOW_COORDS(3)
                float4 color    : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.wn = UnityObjectToWorldNormal(v.normal);
                o.worldPos = wp.xyz;
                o.color = v.color;
                UNITY_TRANSFER_SHADOW(o, v.uv);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 tex = tex2D(_MainTex, i.uv);
                float3 tint = _Color.rgb * _BaseColor.rgb;
                if (dot(tint, float3(1,1,1)) < 0.01) tint = float3(1,1,1);
                float3 amb = _AmbientColor.rgb;
                if (dot(amb, float3(1,1,1)) < 0.01) amb = float3(1,1,1);
                float3 vcol = (dot(i.color.rgb, float3(1,1,1)) < 0.01) ? float3(1,1,1) : i.color.rgb;
                float3 col = tex.rgb * tint * amb * vcol + _EmissionColor.rgb;

                // Real-time directional shadow map attenuation from actresses
                float castShadow = 0.0;
                if (_AgaCastShadowStrength > 0.001)
                {
                    float shadowAtten = UNITY_SHADOW_ATTENUATION(i, i.worldPos);
                    castShadow = (1.0 - shadowAtten) * saturate(_AgaCastShadowStrength) * 0.65;
                }

                // Gakuen Idolmaster (学マス CEDEC2024) unified 3D stage shading:
                // Luminance-adaptive so bright daytime rooms gain airy freshness while dark caves/night
                // stages NEVER wash out or get lifted into milky gray!
                if (_AgaStyleMode > 0.5)
                {
                    float3 N = normalize(i.wn);
                    float3 V = normalize(_WorldSpaceCameraPos.xyz - i.worldPos);
                    float3 L = (dot(_AgaLightDir.xyz, _AgaLightDir.xyz) > 0.001)
                        ? normalize(_AgaLightDir.xyz)
                        : normalize(float3(0.34, 0.57, 0.74));

                    float origLuma = dot(col, float3(0.2126, 0.7152, 0.0722));
                    // 0.0 on dark caves/night rock, 1.0 on bright daylight rooms/offices
                    float brightSurface = smoothstep(0.16, 0.52, origLuma);

                    // 1. Soft PBR-inspired key diffuse + hemisphere bounce harmonized with actress palette
                    float ndl = dot(N, L) * 0.5 + 0.5;
                    float shadeFactor = 1.0 - smoothstep(0.24, 0.76, ndl);
                    float stageShadowDepth = saturate(_AgaGakuShadowStrength) * lerp(0.42, 0.32, brightSurface);
                    float3 warmKey = lerp(float3(1.00, 0.99, 0.97), float3(1.02, 1.01, 0.98), brightSurface);
                    float3 coolShade = lerp(float3(0.76, 0.80, 0.90), float3(0.83, 0.86, 0.96), brightSurface);
                    float3 hemiBounce = lerp(float3(0.90, 0.92, 0.97), float3(1.01, 1.00, 0.99), N.y * 0.5 + 0.5);
                    col *= lerp(warmKey, coolShade, shadeFactor * stageShadowDepth) * hemiBounce;

                    // 2. Per-actress Capsule Contact Ambient Occlusion (grounds feet cleanly on any floor!)
                    float contactAo = 0.0;
                    float upMask = smoothstep(0.55, 0.92, N.y);
                    if (upMask > 0.01 && _AgaActressCount > 0.5)
                    {
                        int count = (int)min(_AgaActressCount, 6.0);
                        [unroll]
                        for (int a = 0; a < 6; a++)
                        {
                            if (a >= count) break;
                            float3 delta = i.worldPos - _AgaActressPos[a].xyz;
                            float xzDist2 = dot(delta.xz, delta.xz);
                            float yClose = exp(-abs(delta.y) * 3.8);
                            // Soft dual-lobe capsule grounding shadow (tight under feet + soft ambient halo)
                            float inner = exp(-xzDist2 * 14.0) * 0.42;
                            float outer = exp(-xzDist2 * 2.8) * 0.22;
                            contactAo = max(contactAo, (inner + outer) * yClose);
                        }
                        contactAo *= upMask;
                    }

                    // Apply real-time cast shadow + capsule AO using GakuMas cool lavender shadow tint
                    float totalGroundShadow = saturate(max(castShadow, contactAo));
                    col = lerp(col, col * float3(0.68, 0.71, 0.83), totalGroundShadow);

                    // 3. Subtle live-stage specular & grazing Fresnel reflection sheen (gated on dark matte rock)
                    float3 H = normalize(L + V);
                    float NoH = saturate(dot(N, H));
                    float NoV = saturate(dot(N, V));
                    float luma = dot(col, float3(0.2126, 0.7152, 0.0722));
                    float sheenGate = smoothstep(0.20, 0.62, luma);
                    float smoothness = lerp(0.26, 0.50, upMask) * sheenGate;
                    float specPow = lerp(14.0, 36.0, smoothness);
                    float spec = pow(NoH, specPow) * (0.04 + 0.05 * upMask) * (1.0 - totalGroundShadow);
                    float fresnel = pow(1.0 - NoV, 4.5) * (0.03 + 0.045 * upMask) * saturate(_AgaGakuRimStrength);
                    float3 envTint = lerp(float3(0.84, 0.90, 1.00), float3(1.00, 0.96, 0.94), N.y * 0.5 + 0.5);
                    col += (spec * float3(1.0, 0.98, 0.95) + fresnel * envTint) * sheenGate;

                    // 4. Luminance-adaptive atmospheric depth perspective:
                    // Bright rooms get subtle airy pastel depth; dark caves get deep cool-shadow depth (ZERO milky washout!)
                    float camDist = length(_WorldSpaceCameraPos.xyz - i.worldPos);
                    float distFactor = smoothstep(10.0, 65.0, camDist);
                    float3 darkDepthCol = col * float3(0.84, 0.90, 1.06);
                    float3 brightAiryCol = lerp(float3(0.82, 0.87, 0.95), float3(0.93, 0.93, 0.97), saturate(N.y * 0.5 + 0.5));
                    float3 depthTarget = lerp(darkDepthCol, brightAiryCol, brightSurface);
                    float fogAmt = distFactor * lerp(0.18, 0.14, brightSurface);
                    col = lerp(col, depthTarget, fogAmt);

                    // Gentle freshness vibrancy polish matching character shader
                    float postLuma = dot(col, float3(0.2126, 0.7152, 0.0722));
                    col = lerp(float3(postLuma, postLuma, postLuma), col, 1.05);
                }
                else if (castShadow > 0.001)
                {
                    col *= lerp(float3(1.0, 1.0, 1.0), float3(0.72, 0.74, 0.84), castShadow);
                }
                // Unified whole-scene stage lighting tint & exposure (defaults to neutral when unset)
                float3 stageTint = (dot(_AgaStageLightTint.rgb, float3(1,1,1)) > 0.001) ? _AgaStageLightTint.rgb : float3(1,1,1);
                float stageExp = (_AgaStageExposure > 0.001) ? _AgaStageExposure : 1.0;
                float sceneDim = (_PhotoSceneLightDim > 0.0001 || _PhotoLightCount > 0.5) ? _PhotoSceneLightDim : 1.0;
                float3 baseMapCol = col;
                col = col * (stageTint * stageExp * sceneDim) + EvaluatePhotoLightsMap(i.worldPos, normalize(i.wn + float3(0, 1e-5, 0)), baseMapCol);
                return fixed4(col, 1.0);
            }
            ENDCG
        }
    }
    FallBack "Unlit/Texture"
}
