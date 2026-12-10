Shader "AgaViewer/Alice_FX_Standard"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _DistTex ("Distortion Texture", 2D) = "gray" {}
        _ClippingPatternTex ("Clipping Pattern Tex", 2D) = "white" {}
        _ClippingGradationTex ("Clipping Gradation Tex", 2D) = "white" {}

        _Color ("Color", Color) = (1, 1, 1, 1)
        _TintColor ("Tint Color", Color) = (1, 1, 1, 1)
        _AddColor ("Add Color", Color) = (0, 0, 0, 0)
        _EmissionColor ("Emission Color", Color) = (0, 0, 0, 0)
        _ScrSpd ("UV Scroll Speed (xy=Main, zw=Dist)", Vector) = (0, 0, 0, 0)
        _RimParam ("Rim Param (x=Exp, y=Bias, z=Scale)", Vector) = (5, -1, 1, 0)

        _Use_Dist_And_Scr ("Use Distortion & Scroll", Float) = 0
        _DistPwr ("Distortion Power", Float) = 0.0
        _ClampTex ("Clamp Main UV", Float) = 0

        _RgbBurst ("RGB Burst", Float) = 1.0
        _OverExpPwr ("Over Exposure Power", Float) = 7.0
        _OverExpScl ("Over Exposure Scale", Float) = 0.0
        _MulRGB2A ("Premultiply RGB by Alpha", Float) = 0
        _MoveAlphaToRGB ("Move Alpha To RGB", Float) = 0
        _Rim_BB_Mode ("Rim / Billboard Mode (0=Normal, 1=Rim, 2=BB)", Float) = 0

        _Use_Cutoff ("Use Alpha Cutoff", Float) = 0
        _Cutoff ("Cutoff", Range(0, 1)) = 0.5
        _MulCutoffToRGB ("Mul Cutoff To RGB", Float) = 0

        _Use_Clipping ("Use Dissolve Clipping", Float) = 0
        _Clipping ("Clipping Threshold", Range(0, 1)) = 0.0
        _ClippingEdgeWidth ("Clipping Edge Width", Float) = 0.03

        [Enum(UnityEngine.Rendering.BlendMode)] _BlendSrc ("Blend Src", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _BlendDst ("Blend Dst", Float) = 1
        [Enum(UnityEngine.Rendering.BlendOp)]   _BlendOp  ("Blend Op", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)]  _Cull     ("Cull Mode", Float) = 0
        _ZWrite ("ZWrite", Float) = 0
    }

    SubShader
    {
        Tags { "Queue"="Transparent+10" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull [_Cull]
        ZWrite [_ZWrite]
        Lighting Off
        BlendOp [_BlendOp]
        Blend [_BlendSrc] [_BlendDst]

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _DistTex;
            float4 _DistTex_ST;
            sampler2D _ClippingPatternTex;
            float4 _ClippingPatternTex_ST;
            sampler2D _ClippingGradationTex;

            float4 _Color;
            float4 _TintColor;
            float4 _AddColor;
            float4 _EmissionColor;
            float4 _ScrSpd;
            float4 _RimParam;

            float _Use_Dist_And_Scr;
            float _DistPwr;
            float _ClampTex;

            float _RgbBurst;
            float _OverExpPwr;
            float _OverExpScl;
            float _MulRGB2A;
            float _BlendSrc;
            float _BlendDst;
            float _MoveAlphaToRGB;
            float _Rim_BB_Mode;

            float _Use_Cutoff;
            float _Cutoff;
            float _MulCutoffToRGB;

            float _Use_Clipping;
            float _Clipping;
            float _ClippingEdgeWidth;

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
                float2 uvMain      : TEXCOORD0;
                float2 uvDist      : TEXCOORD1;
                float2 uvClip      : TEXCOORD2;
                float3 worldNormal : TEXCOORD3;
                float3 viewDir     : TEXCOORD4;
                float4 color       : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = UnityObjectToClipPos(v.vertex);

                float2 mainUv = TRANSFORM_TEX(v.uv, _MainTex);
                float2 distUv = TRANSFORM_TEX(v.uv, _DistTex);
                if (_Use_Dist_And_Scr > 0.5)
                {
                    mainUv += _ScrSpd.xy * _Time.y;
                    distUv += _ScrSpd.zw * _Time.y;
                }

                o.uvMain = mainUv;
                o.uvDist = distUv;
                o.uvClip = TRANSFORM_TEX(v.uv, _ClippingPatternTex);
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.viewDir = _WorldSpaceCameraPos.xyz - wp.xyz;
                o.color = v.color;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float2 uv = i.uvMain;
                if (_Use_Dist_And_Scr > 0.5 && abs(_DistPwr) > 0.0001)
                {
                    float2 distSample = tex2D(_DistTex, i.uvDist).rg * 2.0 - 1.0;
                    uv += distSample * _DistPwr;
                }
                if (_ClampTex > 0.5)
                {
                    uv = saturate(uv);
                }

                float4 tex = tex2D(_MainTex, uv);

                // Safe color tint (preserves legacy _TintColor and Alice/FX_Standard _Color + vertex color)
                float4 tint = _Color * _TintColor * i.color;
                float burst = (_RgbBurst > 0.001) ? min(_RgbBurst, 6.0) : 1.0;

                float3 rgb = tex.rgb * tint.rgb * burst;
                float alpha = saturate(tex.a * tint.a);

                // Alice/FX_Standard _MULRGB2A: the texture's brightness also drives coverage, so dark texels are
                // transparent. Without this, alpha-blended FX with opaque-alpha textures and a black _Color
                // (e.g. eff_4163_tex_WaveS03_fxs darkening ripples) draw as a solid black disc.
                // Only for OneMinusSrcAlpha destinations: additive already hides dark texels, and multiply relies on them.
                if (_MulRGB2A > 0.5 && abs(_BlendDst - 10.0) < 0.5)
                {
                    alpha *= saturate(max(tex.r, max(tex.g, tex.b)));
                }

                if (_MoveAlphaToRGB > 0.5)
                {
                    rgb *= alpha;
                }

                // Over-exposure hot core highlight (Alice/FX_Standard _OverExpPwr / _OverExpScl)
                if (_OverExpScl > 0.001)
                {
                    float core = pow(saturate(max(tex.r, max(tex.g, tex.b))), max(1.0, _OverExpPwr));
                    rgb += core * _OverExpScl * tint.rgb;
                }

                // Additive tint & emission
                rgb += (_AddColor.rgb * _AddColor.a + _EmissionColor.rgb) * alpha;

                // Optional Fresnel / Rim falloff (when _Rim_BB_Mode == 1, e.g. energy shields/lasers)
                if (_Rim_BB_Mode > 0.5 && _Rim_BB_Mode < 1.5)
                {
                    float3 N = normalize(i.worldNormal + float3(0, 0, 1e-5));
                    float3 V = normalize(i.viewDir + float3(0, 0, 1e-5));
                    float ndv = abs(dot(N, V));
                    float rimExp = max(0.25, abs(_RimParam.x));
                    float rim = pow(saturate(1.0 - ndv), rimExp);
                    if (_RimParam.y < -0.1)
                        rim = 1.0 - rim;
                    alpha *= saturate(rim * max(0.1, abs(_RimParam.z)));
                }

                // Optional alpha cutoff
                if (_Use_Cutoff > 0.5)
                {
                    float cut = saturate(_Cutoff);
                    if (alpha < cut) discard;
                    if (_MulCutoffToRGB > 0.5)
                        rgb *= smoothstep(cut, min(1.0, cut + 0.15), alpha);
                }

                // Optional dissolve clipping pattern + edge gradation
                if (_Use_Clipping > 0.5)
                {
                    float pat = tex2D(_ClippingPatternTex, i.uvClip).r;
                    float clipThresh = saturate(_Clipping);
                    if (pat < clipThresh) discard;
                    float edge = saturate((pat - clipThresh) / max(0.005, _ClippingEdgeWidth));
                    float3 grad = tex2D(_ClippingGradationTex, float2(edge, 0.5)).rgb;
                    rgb *= lerp(grad, float3(1.0, 1.0, 1.0), edge);
                }

                // Premultiplied alpha support (_BlendSrc=1, _BlendDst=10, _MulRGB2A=1)
                if (_MulRGB2A > 0.5)
                {
                    rgb *= alpha;
                }

                // Prevent absurd HDR whiteout while keeping vivid luminous energy effects
                rgb = min(rgb, float3(3.5, 3.5, 3.5));

                // Multiply blend (DstColor, Zero) ignores alpha, so transparent texels would darken the scene into a
                // black quad. Fade toward white (the multiply identity) by alpha instead.
                if (abs(_BlendSrc - 2.0) < 0.5 && abs(_BlendDst) < 0.5)
                {
                    rgb = lerp(float3(1.0, 1.0, 1.0), saturate(rgb), saturate(alpha));
                }
                return fixed4(rgb, alpha);
            }
            ENDCG
        }
    }
    FallBack Off
}
