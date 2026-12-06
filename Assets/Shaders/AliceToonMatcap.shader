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
        _GearRecolorActive ("Gear Recolor Active", Float) = 0
        _GearColorA ("Gear Color A (Main)", Color) = (1,1,1,0)
        _GearColorB ("Gear Color B (Sub)", Color) = (1,1,1,0)
        _GearColorC ("Gear Color C (Frame)", Color) = (0.2,0.2,0.25,0)
        _GearColorD ("Gear Color D (Glow)", Color) = (0.2,0.8,1,0)
        _GearRecolorParams ("Gear Recolor Params (Hue,Sat,Val,Finish)", Vector) = (0,1,1,0)
        _GearProtectSkin ("Gear Protect Skin", Float) = 1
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
            float _PhotoLightCount;
            float _PhotoSceneLightDim;
            float4 _PhotoLightPosRange[8];
            float4 _PhotoLightColorInt[8];
            float4 _PhotoLightDirSpot[8];

            float3 EvaluatePhotoLights(float3 worldPos, float3 N, float3 albedo)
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

                    float ndl = saturate(dot(N, L) * 0.62 + 0.38);
                    float3 lCol = _PhotoLightColorInt[k].rgb * _PhotoLightColorInt[k].a;
                    acc += albedo * lCol * (ndl * atten * 0.85);
                }
                return acc;
            }
            float _AgaStyleMode;
            float4 _AgaLightDir;
            float _AgaGakuShadowStrength;
            float _AgaGakuRimStrength;
            float _AgaGakuSssWarmth;
            float _AgaGakuShadowSoftness;
            float _AgaGakuShadowOffset;
            float _AgaCastShadowStrength;
            float _AgaSelfShadowEnabled;
            float _GearRecolorActive;
            float4 _GearColorA;
            float4 _GearColorB;
            float4 _GearColorC;
            float4 _GearColorD;
            float4 _GearRecolorParams;
            float _GearProtectSkin;

            float3 AgaRgbToHsv(float3 c)
            {
                float4 K = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
                float4 p = lerp(float4(c.bg, K.wz), float4(c.gb, K.xy), step(c.b, c.g));
                float4 q = lerp(float4(p.xyw, c.r), float4(c.r, p.yzx), step(p.x, c.r));
                float d = q.x - min(q.w, q.y);
                float e = 1.0e-5;
                return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
            }

            float3 AgaHsvToRgb(float3 c)
            {
                float4 K = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
                float3 p = abs(frac(c.xxx + K.xyz) * 6.0 - K.www);
                return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y);
            }

            float3 ApplyAgaGearRecolor(float3 baseCol)
            {
                if (_GearRecolorActive < 0.5) return baseCol;
                float skinMask = 0.0;
                if (_GearProtectSkin > 0.5)
                {
                    skinMask = smoothstep(0.05, 0.17, baseCol.r - baseCol.b)
                             * smoothstep(0.52, 0.76, baseCol.r)
                             * smoothstep(0.36, 0.64, baseCol.g);
                }
                float3 hsv = AgaRgbToHsv(baseCol);
                float origSat = hsv.y;
                hsv.x = frac(hsv.x + _GearRecolorParams.x);
                hsv.y = saturate(hsv.y * _GearRecolorParams.y);
                hsv.z = saturate(hsv.z * _GearRecolorParams.z);
                float3 shifted = AgaHsvToRgb(hsv);
                float luma = dot(shifted, float3(0.2126, 0.7152, 0.0722));
                float3 painted = shifted;
                float strA = saturate(_GearColorA.a);
                float strB = saturate(_GearColorB.a);
                float subMask = (strB > 0.001) ? smoothstep(0.18, 0.42, origSat) : 0.0;
                float shadeCurve = lerp(0.18, 1.20, smoothstep(0.04, 0.92, luma));
                if (strA > 0.001) painted = lerp(painted, _GearColorA.rgb * shadeCurve, strA * (1.0 - subMask));
                if (strB > 0.001) painted = lerp(painted, _GearColorB.rgb * shadeCurve, strB * subMask);
                float strC = saturate(_GearColorC.a);
                if (strC > 0.001)
                {
                    float frameMask = 1.0 - smoothstep(0.12, 0.34, luma);
                    painted = lerp(painted, _GearColorC.rgb * lerp(0.24, 0.96, saturate(luma * 3.0)), frameMask * strC * 0.85);
                }
                return lerp(baseCol, saturate(painted), 1.0 - skinMask);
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

                float3 baseCol = ApplyAgaGearRecolor(tex.rgb * _BaseColor.rgb);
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
                    float NoL = lerp(dot(normalMatS, matcapLight), worldNoL, 0.68);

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
                    float3 sceneTone = lerp(float3(1.0, 1.0, 1.0), ambCol, 0.45);
                    float3 ramped = lerp(gakuBase, gakuBase * saturate(float3(0.75, 0.78, 0.89) * sceneTone), combinedShadow * saturate(_AgaGakuShadowStrength));
                    ramped *= lerp(0.95, 1.04, saturate(N.y * 0.5 + 0.5));

                    float3 L_spec = normalize(lerp(worldL, V, 0.18));
                    float3 H = normalize(L_spec + V);
                    float NoH = saturate(dot(N, H));
                    float LoH = saturate(dot(L_spec, H));
                    float r2 = 0.14;
                    float dDenom = NoH * NoH * (r2 - 1.0) + 1.00001;
                    float ggx = r2 / ((dDenom * dDenom) * max(0.1, LoH * LoH) * 3.5);
                    float3 specular = float3(0.075, 0.075, 0.08) * sceneTone * min(ggx, 2.8) * (1.0 - combinedShadow * 0.85) * smoothstep(0.05, 0.55, NoL);

                    float rimNdotV = saturate(1.0 - saturate(dot(N, V)));
                    float rimAngleGate = smoothstep(-0.22, 0.38, worldNoL + 0.25);
                    float3 rimColGaku = lerp(sceneTone * 1.05, ramped * 1.18, 0.72) * (pow(rimNdotV, 4.6) * saturate(_AgaGakuRimStrength) * rimAngleGate * 0.46);

                    float3 gakuFinal = ramped * 0.97 + specular + rimColGaku + _AmbientLight.rgb + _AgaAmbientLight.rgb;
                    col = lerp(matcapTinted + _EmissionColor.rgb, gakuFinal, i.color.a);
                }

                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                float sceneDim = (_PhotoSceneLightDim > 0.0001 || _PhotoLightCount > 0.5) ? _PhotoSceneLightDim : 1.0;
                float outAlpha = (_AgaForceOpaque > 0.5) ? 1.0 : saturate(_Cutoff);

                float3 finalCol = col * (boost * sceneDim) + EvaluatePhotoLights(i.worldPos, N, baseCol);
                return fixed4(finalCol, outAlpha);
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
