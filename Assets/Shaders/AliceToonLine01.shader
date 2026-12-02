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
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "IgnoreProjector"="True" }

        // Pass 1: Exact AGA Toon surface (1:1 port of Alice/Alice_Toon_Line_01_Home GLSL)
        Pass
        {
            Name "TOON_MAIN"
            Cull Back
            ZWrite On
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
            float4 _RimColor;
            float4 _EmissionColor;
            float4 _CheekColor;
            float _Cutoff;

            // Global viewer / in-game lighting controls (set from AgaViewerApp)
            float4 _AgaAmbientColor;
            float4 _AgaAmbientLight;
            float4 _AgaRimTint;
            float _AgaRimScale;
            float _AgaGlobalLightBoost;
            float _AgaGlobalCheekBoost;
            float _AgaForceOpaque;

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
                float3 viewDir     : TEXCOORD1;
                float3 worldNormal : TEXCOORD2;
                float4 color       : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 worldPos = mul(unity_ObjectToWorld, v.vertex);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.viewDir = _WorldSpaceCameraPos.xyz - worldPos.xyz;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.color = v.color;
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

                // Cheek blush tint using (1 - vertex.b) * cheekAlpha
                float cheekAlpha = saturate(_CheekColor.a + _AgaGlobalCheekBoost);
                float cheekMask = (1.0 - i.color.b) * cheekAlpha;
                float3 cheekTint = (dot(_CheekColor.rgb, float3(1,1,1)) < 0.01) ? float3(1.0, 0.78, 0.78) : _CheekColor.rgb;
                col = lerp(col, col * cheekTint, cheekMask);

                // Optional brightness multiplier from Scene tab (defaults to 1.0 when unset)
                float boost = (_AgaGlobalLightBoost > 0.001) ? _AgaGlobalLightBoost : 1.0;
                col *= boost;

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
                    float scaledWidth = _OutlineWidth * rMask * globalScale * clamp(camDist * 0.42, 0.35, 1.9);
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
                float3 darkTex = tex.rgb * _BaseColor.rgb * 0.38;
                float3 lineCol = lerp(darkTex, _LineColor.rgb, 0.40);
                float outAlpha = (_AgaForceOpaque > 0.5) ? 1.0 : saturate(_Cutoff);
                return fixed4(lineCol, outAlpha);
            }
            ENDCG
        }
    }
    FallBack "Diffuse"
}
