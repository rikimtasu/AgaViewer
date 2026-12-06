Shader "AgaViewer/Alice_Toon_Line_01_Home"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _BaseColor ("Base Color", Color) = (1,1,1,1)
        _LineColor ("Line Color", Color) = (0.23,0.23,0.23,1)
        _AmbientColor ("Ambient Color", Color) = (1,1,1,1)
        _AmbientLight ("Ambient Light", Color) = (0,0,0,1)
        _RimColor ("Rim Color", Color) = (0.235,0.235,0.235,1)
        _EmissionColor ("Emission Color", Color) = (0,0,0,1)
        _Cutoff ("Cutoff", Range(0,1)) = 1
        _CheekColor ("Cheek Color", Color) = (1,0.8,0.8,0)
        _Ignore_Outline ("Ignore Outline", Float) = 0
        _OutlineWidth ("Outline Width", Float) = 0.0014
        _Matcap ("Matcap", 2D) = "black" {}
        _MaskTex ("Mask Tex", 2D) = "black" {}
        _IsFaceMesh ("Is Face Mesh", Float) = 0
        _IsHairMesh ("Is Hair Mesh", Float) = 0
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

        // Pass 1: Exact AGA Toon surface (1:1 port of Alice/Alice_Toon_Line_01_Home GLSL) + GakuMas + Realtime Shadows
        Pass
        {
            Name "TOON_MAIN"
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
            float4 _BaseColor;
            float4 _AmbientColor;
            float4 _AmbientLight;
            float4 _RimColor;
            float4 _EmissionColor;
            float4 _CheekColor;
            float _Cutoff;
            float _IsFaceMesh;
            float _IsHairMesh;
            float _GearRecolorActive;
            float4 _GearColorA;
            float4 _GearColorB;
            float4 _GearColorC;
            float4 _GearColorD;
            float4 _GearRecolorParams; // x=HueShift, y=Sat, z=Val, w=Finish (0=Matte, 1=Glossy, 2=Metallic)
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

            float ApplyAgaGearRecolor(inout float3 baseCol, inout float3 unlitCol, float vAlpha)
            {
                if (_GearRecolorActive < 0.5) return 0.0;

                // Protect bare skin on gear meshes that include arms/thighs
                float skinMask = 0.0;
                if (_GearProtectSkin > 0.5)
                {
                    skinMask = smoothstep(0.05, 0.17, baseCol.r - baseCol.b)
                             * smoothstep(0.52, 0.76, baseCol.r)
                             * smoothstep(0.36, 0.64, baseCol.g);
                }
                float armorMask = 1.0 - skinMask;

                float3 hsv = AgaRgbToHsv(baseCol);
                float origSat = hsv.y;
                hsv.x = frac(hsv.x + _GearRecolorParams.x);
                hsv.y = saturate(hsv.y * _GearRecolorParams.y);
                hsv.z = saturate(hsv.z * _GearRecolorParams.z);
                float3 shifted = AgaHsvToRgb(hsv);

                float luma = dot(shifted, float3(0.2126, 0.7152, 0.0722));
                float3 painted = shifted;

                // Zone A: Main Armor (bright/neutral plates, or full armor when Color B is inactive)
                float strA = saturate(_GearColorA.a);
                float strB = saturate(_GearColorB.a);
                float subMask = (strB > 0.001) ? smoothstep(0.18, 0.42, origSat) : 0.0;
                float shadeCurve = lerp(0.18, 1.20, smoothstep(0.04, 0.92, luma));

                if (strA > 0.001)
                {
                    float3 colA = _GearColorA.rgb * shadeCurve;
                    painted = lerp(painted, colA, strA * (1.0 - subMask));
                }

                // Zone B: Sub Armor / Colored Trim (saturated plates)
                if (strB > 0.001)
                {
                    float3 colB = _GearColorB.rgb * shadeCurve;
                    painted = lerp(painted, colB, strB * subMask);
                }

                // Zone C: Dark Mechanical Frame / Joints (low luminance)
                float strC = saturate(_GearColorC.a);
                if (strC > 0.001)
                {
                    float frameMask = 1.0 - smoothstep(0.12, 0.34, luma);
                    float3 colC = _GearColorC.rgb * lerp(0.24, 0.96, saturate(luma * 3.0));
                    painted = lerp(painted, colC, frameMask * strC * 0.85);
                }

                baseCol = lerp(baseCol, saturate(painted), armorMask);

                // Zone D: Glowing Energy Lines / Thrusters (vAlpha < 0.5)
                float strD = saturate(_GearColorD.a);
                if (vAlpha < 0.5 && strD > 0.001)
                {
                    float eLuma = dot(unlitCol, float3(0.2126, 0.7152, 0.0722));
                    unlitCol = lerp(unlitCol, _GearColorD.rgb * max(eLuma * 1.4, 0.50), strD * armorMask);
                }
                else
                {
                    unlitCol = baseCol + _EmissionColor.rgb;
                }
                return armorMask;
            }

            float3 ComputeGearFinishSpec(float3 baseCol, float3 N, float3 V, float3 lightDir, float armorMask)
            {
                float fin = _GearRecolorParams.w;
                if (_GearRecolorActive < 0.5 || fin < 0.5 || armorMask < 0.01)
                    return float3(0.0, 0.0, 0.0);

                float3 L = (dot(lightDir, lightDir) > 0.001)
                    ? normalize(lightDir)
                    : normalize(float3(0.34, 0.57, 0.74));
                float3 H = normalize(L + V);
                float NoH = saturate(dot(N, H));
                float NoV = saturate(dot(N, V));
                if (fin < 1.5)
                {
                    // Glossy (260-519): crisp clear-coat highlight
                    float gloss = pow(NoH, 48.0) * 0.34 + pow(1.0 - NoV, 4.0) * 0.08;
                    return float3(1.0, 0.99, 0.98) * (gloss * armorMask);
                }
                else
                {
                    // Metallic (520-524): strong tinted metallic sheen + grazing Fresnel
                    float spec = pow(NoH, 22.0) * 0.52 + pow(NoH, 6.0) * 0.14;
                    float fres = pow(1.0 - NoV, 3.0) * 0.24;
                    float3 metalTint = lerp(baseCol * 1.25, float3(1.0, 0.98, 0.95), 0.30);
                    return metalTint * ((spec + fres) * armorMask);
                }
            }

            // Global viewer / in-game lighting controls (set from AgaViewerApp)
            float4 _AgaAmbientColor;
            float4 _AgaAmbientLight;
            float4 _AgaRimTint;
            float _AgaRimScale;
            float _AgaGlobalLightBoost;
            float _AgaGlobalCheekBoost;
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

                    // Soft anime wrap-diffuse so studio point/spot lights flatter toon skin & cloth
                    float ndl = saturate(dot(N, L) * 0.62 + 0.38);
                    float3 lCol = _PhotoLightColorInt[k].rgb * _PhotoLightColorInt[k].a;
                    acc += albedo * lCol * (ndl * atten * 0.85);
                }
                return acc;
            }

            // Gakuen Idolmaster (GakuMas) stylized anime cel-shading & shadow quality globals
            float _AgaStyleMode;           // 0 = Original AGA, 1 = Gakuen Idolmaster
            float4 _AgaLightDir;           // Normalized world direction toward directional key light
            float _AgaGakuShadowStrength;  // Cel shadow depth (default ~0.72)
            float _AgaGakuRimStrength;     // Crisp lit-side idol rim highlight (default ~0.65)
            float _AgaGakuSssWarmth;       // Warm peach/coral terminator band (default ~0.65)
            float _AgaGakuShadowSoftness;  // Smooth anti-aliased cel ramp feather width (default ~0.28)
            float _AgaGakuShadowOffset;    // Shadow terminator threshold offset (default ~0.14)
            float _AgaCastShadowStrength;  // Real-time directional shadow map blend strength (0 when Off)
            float _AgaSelfShadowEnabled;   // 1 = allow character self-shadowing from shadow map, 0 = stage-only

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
                float4 color  : COLOR;
            };

            struct v2f
            {
                float4 pos              : SV_POSITION;
                float2 uv               : TEXCOORD0;
                float3 viewDir          : TEXCOORD1;
                float3 worldNormal      : TEXCOORD2;
                float3 faceSmoothNormal : TEXCOORD3;
                float3 worldPos         : TEXCOORD4;
                UNITY_SHADOW_COORDS(5)
                float4 color            : COLOR;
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
                // Smooth bump-free ellipsoid normal for anime faces (eliminates nose/eye-socket/mouth shadow blotches)
                float3 faceLocalDir = (v.vertex.xyz - float3(0.0, 0.010, 0.071)) * float3(1.0, 0.85, 0.70);
                o.faceSmoothNormal = UnityObjectToWorldNormal(normalize(faceLocalDir + float3(0.0, -0.0001, 0.0)));
                o.worldPos = worldPos.xyz;
                o.color = v.color;
                UNITY_TRANSFER_SHADOW(o, v.uv);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float3 V = normalize(i.viewDir);
                float3 N = normalize(i.worldNormal);

                // Exact AGA rim curve: min(pow(abs(dot(V, N)) * 4.8, 1.3), 1.0)
                float ndotv = abs(dot(V, N)) * 4.8;
                float rimFactor = min(pow(max(ndotv, 1e-4), 1.3), 1.0);

                fixed4 tex = tex2D(_MainTex, i.uv);
                float3 baseCol = tex.rgb * _BaseColor.rgb;
                float3 unlitCol = baseCol + _EmissionColor.rgb;
                float gearArmorMask = ApplyAgaGearRecolor(baseCol, unlitCol, i.color.a);

                float3 ambCol = _AmbientColor.rgb;
                if (dot(ambCol, float3(1,1,1)) < 0.01) ambCol = float3(1,1,1);
                // Apply official in-game AvatarAmbientColor global tint (_AgaAmbientColor.a > 0 when active)
                if (_AgaAmbientColor.a > 0.001) ambCol *= _AgaAmbientColor.rgb;

                float rimScale = (_AgaRimScale > -0.001) ? _AgaRimScale : 1.0;
                float3 rimTint = (_AgaRimTint.a > 0.001) ? _AgaRimTint.rgb : float3(1,1,1);
                float3 rimCol = _RimColor.rgb * rimTint * rimScale;

                float3 ambBase = baseCol * ambCol;
                float3 rimmed = lerp(ambBase + rimCol, ambBase, rimFactor);
                float3 litCol = lerp(ambBase, rimmed, i.color.g) + _AmbientLight.rgb + _AgaAmbientLight.rgb;

                // Blend between unlit+emission and ambient+rim via vertex alpha (exact AGA formula)
                float3 col = lerp(unlitCol, litCol, i.color.a);

                // Authentic Gakuen Idolmaster (学マス) shading ported from Yu-ki016/GakumasSample (GakumasCommon.hlsl)
                // Note: When _AgaStyleMode < 0.5 (Original AGA), skip this entire block so Original AGA stays
                // 100% bit-for-bit faithful to the authentic Alice Gear Aegis shader (no self-shadow dimming!).
                if (_AgaStyleMode > 0.5)
                {
                    bool isFace = _IsFaceMesh > 0.5;
                    bool isHair = !isFace && (_IsHairMesh > 0.5);
                    // On anime face meshes, use the smooth bump-free head ellipsoid normal so eye sockets,
                    // nose bridge, and mouth crease NEVER cast ugly dark blotches!
                    float3 shadeN = isFace ? normalize(i.faceSmoothNormal) : N;

                    // Start cleanly from energy-conserving base albedo (do NOT double-stack AGA additive rim!)
                    float3 gakuBase = ambBase;

                    // 1. GakuMas MatCap-space orthonormal basis (ViewSide, ViewUp, ViewDir) + user key light blend
                    float3 camUp = UNITY_MATRIX_V[1].xyz;
                    float3 viewSide = normalize(cross(V, camUp));
                    float3 viewUp = normalize(cross(viewSide, V));
                    float3x3 worldToMatcap = float3x3(viewSide, viewUp, V);
                    float3 normalMatS = mul(worldToMatcap, shadeN);

                    // GakuMas SetGlobalAttributes default MatCap light: normalize(0.34, 0.57, 0.74)
                    float3 matcapLight = normalize(float3(0.34, 0.57, 0.74));
                    float matcapNoL = dot(normalMatS, matcapLight);
                    float3 worldL = (dot(_AgaLightDir.xyz, _AgaLightDir.xyz) > 0.001)
                        ? normalize(_AgaLightDir.xyz)
                        : normalize(float3(0.34, 0.57, 0.74));
                    float worldNoL = dot(shadeN, worldL);
                    // Face & Hair stay gently camera-stabilized; costume/gear follows the actual scene key light
                    float worldWeight = isFace ? 0.30 : (isHair ? 0.38 : 0.68);
                    float NoL = lerp(matcapNoL, worldNoL, worldWeight);

                    // Smooth C1 skin-vs-cloth transition (eliminates harsh color stepping on translucent fabrics over skin)
                    float skinLike = isFace
                        ? 1.0
                        : (isHair ? 0.0 : smoothstep(0.02, 0.22, gakuBase.r - gakuBase.b) * smoothstep(0.32, 0.68, gakuBase.r));
                    float baseLuma = dot(gakuBase, float3(0.2126, 0.7152, 0.0722));

                    // 2. Smooth, screen-space anti-aliased GakuMas cel ramp (softer feather on face/hair/skin, crisp-smooth on cloth/gear)
                    float shadowOffset = isFace ? 0.04 : (isHair ? _AgaGakuShadowOffset * 0.65 : _AgaGakuShadowOffset);
                    float baseLighting = saturate(NoL * 0.5 + 0.5 - shadowOffset);
                    float fw = fwidth(baseLighting) * 1.5;
                    float userSoft = (_AgaGakuShadowSoftness > 0.001) ? _AgaGakuShadowSoftness : 0.28;
                    float halfW = isFace
                        ? max(max(userSoft * 0.65, 0.18), fw)
                        : (isHair
                            ? max(max(userSoft * 0.72, 0.17), fw)
                            : max(lerp(userSoft * 0.52, max(userSoft * 0.75, 0.19), skinLike), fw));
                    float center = isFace ? 0.31 : (isHair ? 0.38 : lerp(0.45, 0.39, skinLike));
                    float rampShadow = 1.0 - smoothstep(center - halfW, center + halfW, baseLighting);

                    // Optional high-res self-shadowing (only in GakuMas mode when Self toggle is enabled)
                    float castSelf = 0.0;
                    if (_AgaCastShadowStrength > 0.001 && _AgaSelfShadowEnabled > 0.5)
                    {
                        float shadowAtten = UNITY_SHADOW_ATTENUATION(i, i.worldPos);
                        float litFront = smoothstep(-0.10, 0.25, worldNoL);
                        castSelf = (1.0 - shadowAtten) * saturate(_AgaCastShadowStrength) * litFront * (isFace ? 0.22 : (isHair ? 0.45 : 0.75));
                    }
                    float combinedShadow = max(rampShadow, castSelf);
                    float shadowIntensity = saturate(_AgaGakuShadowStrength) * (isFace ? 0.38 : (isHair ? 0.74 : lerp(1.0, 0.72, skinLike)));

                    // Scene-harmonized costume shadow (adapts to warm/cool stage ambient & prevents dark cloth crush)
                    float3 sceneTone = lerp(float3(1.0, 1.0, 1.0), ambCol, 0.45);
                    float darkClothLift = lerp(0.09, 0.0, smoothstep(0.06, 0.34, baseLuma)) * (1.0 - skinLike);
                    float3 clothShadeMul = saturate(float3(0.76, 0.78, 0.88) * sceneTone + darkClothLift);
                    float3 skinShadeMul  = isFace ? float3(0.93, 0.82, 0.80) : float3(0.89, 0.76, 0.75);
                    float3 shadeMul = lerp(clothShadeMul, skinShadeMul, skinLike);
                    float3 shadeCol = gakuBase * shadeMul;

                    // Smooth GakuMas warm SSS terminator saturation tracking Shadow Softness
                    float bandScale = 1.0 / max(halfW * 1.65, 0.12);
                    float termBand = exp(-pow((baseLighting - center) * bandScale, 2.0)) * saturate(_AgaGakuSssWarmth);
                    float3 termTint = lerp(float3(0.98, 0.94, 0.96) * sceneTone, float3(1.02, 0.88, 0.84), skinLike);
                    float3 ramped = lerp(gakuBase, shadeCol, combinedShadow * shadowIntensity);
                    ramped = lerp(ramped, ramped * termTint, termBand * (isFace ? 0.20 : (isHair ? 0.22 : 0.34)));

                    // Subtle GakuMas hemisphere top/bottom bounce so costume collars, shoulders, and pleats read cleanly
                    float hemiWrap = lerp(0.94, 1.04, saturate(shadeN.y * 0.5 + 0.5));
                    ramped *= lerp(1.0, hemiWrap, (isFace || isHair) ? 0.25 : 0.85);

                    // GakuMas SkinSaturation subtle vibrancy polish
                    float lumR = dot(ramped, float3(0.2126, 0.7152, 0.0722));
                    ramped = lerp(float3(lumR, lumR, lumR), ramped, 1.0 + 0.05 * skinLike);

                    // 3. Energy-conserving diffuse + Hair Anisotropic (_RENDERMODE_ANISOTROPIC) / Costume GGX + Velvet Sheen
                    float3 diffuse = ramped * (isFace ? 1.0 : 0.97);
                    float3 specular = float3(0.0, 0.0, 0.0);
                    if (isHair)
                    {
                        // Smooth, crown-pole-safe Kajiya-Kay hair angel-ring highlight (no discontinuity at top of head)
                        float poleFade = smoothstep(0.94, 0.50, abs(N.y));
                        float3 rawT = float3(0.0, 1.0, 0.0) - N * N.y;
                        float tLen = length(rawT);
                        float3 hairT = (tLen > 1e-4) ? (rawT / tLen) : float3(0.0, 0.0, 1.0);
                        float3 L_hair = normalize(lerp(worldL, V, 0.35));
                        float3 H_hair = normalize(L_hair + V);
                        float3 t1 = normalize(hairT - N * 0.12);
                        float3 t2 = normalize(hairT + N * 0.08);
                        float th1 = dot(t1, H_hair);
                        float th2 = dot(t2, H_hair);
                        float sinTH1 = sqrt(saturate(1.0 - th1 * th1));
                        float sinTH2 = sqrt(saturate(1.0 - th2 * th2));
                        float hairSpec1 = pow(sinTH1, 18.0) * 0.18;
                        float hairSpec2 = pow(sinTH2, 8.0) * 0.09;
                        float hairGate = poleFade * (1.0 - combinedShadow * 0.75) * smoothstep(-0.10, 0.50, NoL) * lerp(0.25, 1.0, i.color.g);
                        specular = (hairSpec1 * sceneTone + hairSpec2 * gakuBase * 1.25) * hairGate;
                    }
                    else if (!isFace)
                    {
                        // World-light-aware GGX highlight + soft GakuMas fabric velvet sheen on costume cloth
                        float3 L_spec = normalize(lerp(worldL, V, 0.18));
                        float3 H = normalize(L_spec + V);
                        float NoH = saturate(dot(shadeN, H));
                        float LoH = saturate(dot(L_spec, H));
                        float roughness = lerp(0.42, 0.60, skinLike);
                        float r2 = roughness * roughness;
                        float dDenom = NoH * NoH * (r2 - 1.0) + 1.00001;
                        float ggx = r2 / ((dDenom * dDenom) * max(0.1, LoH * LoH) * (roughness * 4.0 + 2.0));
                        float specGate = (1.0 - combinedShadow * 0.85) * smoothstep(0.05, 0.55, NoL) * lerp(0.45, 1.0, i.color.g);
                        float3 ggxSpec = lerp(float3(0.06, 0.06, 0.065), float3(0.035, 0.032, 0.03), skinLike) * sceneTone * min(ggx, 2.8) * specGate;

                        float clothFresnel = pow(1.0 - saturate(dot(shadeN, V)), 3.2);
                        float3 fabricSheen = lerp(gakuBase * 0.65 + 0.35, sceneTone, 0.5) * (clothFresnel * 0.085 * (1.0 - skinLike) * smoothstep(-0.15, 0.55, NoL) * lerp(0.35, 1.0, i.color.g));
                        specular = ggxSpec + fabricSheen;
                    }

                    // 4. Light-aware GakuMas Rim Light (tight/smooth on face & hair; broad silhouette wrap on costume/gear)
                    float rimNdotV = saturate(1.0 - saturate(dot(shadeN, V)));
                    float rimPow = pow(rimNdotV, (isFace || isHair) ? 7.5 : 4.6);
                    float rimAngleGate = smoothstep(-0.22, 0.38, (isHair ? NoL : worldNoL) + 0.25);
                    float rimMask = lerp(0.35, 1.0, i.color.g) * saturate(_AgaGakuRimStrength) * rimAngleGate * (isFace ? 0.22 : (isHair ? 0.55 : 1.0));
                    float3 rimColGaku = lerp(sceneTone * 1.05, ramped * 1.18, 0.72) * (rimPow * rimMask * 0.44);

                    float3 gakuFinal = diffuse + specular + rimColGaku + _AmbientLight.rgb + _AgaAmbientLight.rgb;
                    // Preserve unlit emissive details (eyes/lights where i.color.a == 0) cleanly without blowing out
                    col = lerp(unlitCol, gakuFinal, i.color.a);
                }

                // Cheek blush tint using (1 - vertex.b) * cheekAlpha
                float cheekAlpha = saturate(_CheekColor.a + _AgaGlobalCheekBoost);
                float cheekMask = (1.0 - i.color.b) * cheekAlpha;
                float3 cheekTint = (dot(_CheekColor.rgb, float3(1,1,1)) < 0.01) ? float3(1.0, 0.78, 0.78) : _CheekColor.rgb;
                col = lerp(col, col * cheekTint, cheekMask);

                // Optional brightness multiplier from Scene tab (defaults to 1.0 when unset)
                col += ComputeGearFinishSpec(baseCol, N, V, _AgaLightDir.xyz, gearArmorMask) * i.color.a;
                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                float sceneDim = (_PhotoSceneLightDim > 0.0001 || _PhotoLightCount > 0.5) ? _PhotoSceneLightDim : 1.0;
                col = col * (boost * sceneDim) + EvaluatePhotoLights(i.worldPos, N, baseCol);

                // Battle gear materials store _Cutoff = 0.5 as an alpha-test threshold, not 50% opacity.
                // Keep gear solid opaque when _AgaForceOpaque > 0.5 (default ON).
                float outAlpha = (_AgaForceOpaque > 0.5) ? 1.0 : saturate(_Cutoff);
                return fixed4(col, outAlpha);
            }
            ENDCG
        }

        // Pass 2: Anime Inverted-Hull Outline strictly respecting vertex.r mask (0 on nose/mouth/eyes!)
        Pass
        {
            Name "TOON_OUTLINE"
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

            float _AgaGlobalOutlineScale;
            float _AgaForceOpaque;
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
                // Strictly respect v.color.r so zero-weighted face features (nose, mouth, eyelids) never draw blobs
                float rMask = v.color.r;
                bool drawLine = (_Ignore_Outline < 0.5) && (rMask > 0.02) && (globalScale > 0.001);

                float3 worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                if (drawLine)
                {
                    float3 worldNormal = UnityObjectToWorldNormal(v.normal);
                    float camDist = distance(_WorldSpaceCameraPos.xyz, worldPos);
                    float styleWidthMul = (_AgaStyleMode > 0.5) ? 0.72 : 1.0;
                    float scaledWidth = _OutlineWidth * rMask * globalScale * styleWidthMul * clamp(camDist * 0.42, 0.35, 1.9);
                    worldPos += worldNormal * scaledWidth;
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
                float3 lineCol;
                if (_AgaStyleMode > 0.5)
                {
                    // GakuMas fine colored-albedo ink lines (warm tinted dark albedo instead of harsh black)
                    lineCol = baseRgb * float3(0.46, 0.38, 0.42);
                }
                else
                {
                    float3 darkTex = baseRgb * 0.38;
                    lineCol = lerp(darkTex, _LineColor.rgb, 0.40);
                }
                float outAlpha = (_AgaForceOpaque > 0.5) ? 1.0 : saturate(_Cutoff);
                return fixed4(lineCol, outAlpha);
            }
            ENDCG
        }

        // Pass 3: Real-time Directional Shadow Caster (supports 512..8192 custom shadow map resolutions)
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
    FallBack "Diffuse"
}
