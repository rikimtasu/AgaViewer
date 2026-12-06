Shader "AgaViewer/PhotoPostFx"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Brightness ("Brightness", Float) = 1.0
        _Contrast ("Contrast", Float) = 1.0
        _Saturation ("Saturation", Float) = 1.0
        _Vignette ("Vignette", Float) = 0.0
        _Bloom ("Bloom", Float) = 0.0
        _Bokeh ("Background Bokeh DOF", Float) = 0.0
        _FocusDist ("Focus Distance", Float) = 2.6
        _FocusRange ("Focus Range", Float) = 1.1
        _DofFalloff ("DOF Falloff", Float) = 4.5
        _NearBlur ("Near Field Blur", Float) = 0.0
        _BokehHighlight ("Bokeh Highlight Pop", Float) = 0.65
        _FocusPeaking ("Focus Plane Guide", Float) = 0.0
        _Exposure ("Exposure EV", Float) = 0.0
        _Temperature ("Color Temperature", Float) = 0.0
        _ChromaticAberration ("Chromatic Aberration", Float) = 0.0
        _FilmGrain ("Film Grain", Float) = 0.0
        _Sharpness ("Clarity Sharpness", Float) = 0.0
        _Letterbox ("Cinematic Letterbox", Float) = 0.0
        _Tint ("Tint", Color) = (1,1,1,1)
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    float4 _MainTex_TexelSize;
    sampler2D _BokehTex;
    float4 _BokehTex_TexelSize;
    sampler2D _CameraDepthTexture;

    float _Brightness;
    float _Contrast;
    float _Saturation;
    float _Vignette;
    float _Bloom;
    float _Bokeh;
    float _FocusDist;
    float _FocusRange;
    float _DofFalloff;
    float _NearBlur;
    float _BokehHighlight;
    float _FocusPeaking;
    float _Exposure;
    float _Temperature;
    float _ChromaticAberration;
    float _FilmGrain;
    float _Sharpness;
    float _Letterbox;
    float4 _Tint;

    // Photo Mode Camera Depth-of-Field CoC:
    // Sharp band around [_FocusDist - halfRange, _FocusDist + halfRange], smooth falloff into background
    // and optional foreground near-field blur.
    float ComputeDofCoc(float2 uv, out float nearFactor)
    {
        float2 duv = uv;
        #if UNITY_UV_STARTS_AT_TOP
        if (_MainTex_TexelSize.y < 0.0)
            duv.y = 1.0 - duv.y;
        #endif
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, duv);
        float eyeDepth = LinearEyeDepth(rawDepth);

        float halfRange = max(_FocusRange * 0.5, 0.15);
        float falloff = max(_DofFalloff, 0.4);

        float farStart = _FocusDist + halfRange;
        float farCoc = smoothstep(farStart, farStart + falloff, eyeDepth);

        float nearStart = max(0.15, _FocusDist - halfRange);
        float nearEnd = max(0.05, nearStart - falloff * 0.45);
        nearFactor = (_NearBlur > 0.001) ? (1.0 - smoothstep(nearEnd, nearStart, eyeDepth)) * saturate(_NearBlur) : 0.0;

        return max(farCoc, nearFactor);
    }

    float Luma709(float3 c)
    {
        return dot(c, float3(0.2126, 0.7152, 0.0722));
    }

    float3 SampleBloomTap(float2 uv)
    {
        float3 s = tex2D(_MainTex, uv).rgb;
        float l = Luma709(s);
        float hiBloom = smoothstep(0.90, 1.15, l);
        float diffusion = smoothstep(0.58, 0.96, l) * 0.22;
        return s * (hiBloom + diffusion);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: BokehPrefilter (Half-res CoC + highlight "玉ボケ" pre-weighting)
        Pass
        {
            Name "BOKEH_PREFILTER"
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragPrefilter

            float4 fragPrefilter(v2f_img i) : SV_Target
            {
                float3 rgb = tex2D(_MainTex, i.uv).rgb;
                float nearF;
                float coc = ComputeDofCoc(i.uv, nearF);
                float hiBoost = 1.0 + smoothstep(0.70, 1.05, Luma709(rgb)) * max(0.0, _BokehHighlight);
                return float4(rgb * (coc * hiBoost), coc);
            }
            ENDCG
        }

        // Pass 1: BokehBlur (Half-res 16-tap Vogel-spiral disc bokeh gather with in-focus rejection)
        Pass
        {
            Name "BOKEH_BLUR"
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragBokehBlur

            float4 fragBokehBlur(v2f_img i) : SV_Target
            {
                float4 center = tex2D(_MainTex, i.uv);
                float centerCoc = center.a;
                if (centerCoc <= 0.01)
                    return float4(0.0, 0.0, 0.0, 0.0);

                float2 tx = _MainTex_TexelSize.xy;
                float radius = centerCoc * _Bokeh * 13.0;
                float3 acc = center.rgb;
                float wSum = centerCoc;

                static const float kGoldenAngle = 2.39996323;
                [unroll]
                for (int k = 0; k < 16; k++)
                {
                    float r = sqrt(((float)k + 0.5) / 16.0);
                    float a = (float)k * kGoldenAngle;
                    float2 dir = float2(cos(a), sin(a)) * r;
                    float4 tap = tex2D(_MainTex, i.uv + dir * tx * radius);
                    float w = smoothstep(0.02, 0.20, tap.a);
                    acc += tap.rgb * w;
                    wSum += tap.a * w;
                }
                return float4(acc / max(wSum, 1e-4), centerCoc);
            }
            ENDCG
        }

        // Pass 2: BokehPostBlur (Half-res 4-tap tent filter to eliminate disc-tap stippling)
        Pass
        {
            Name "BOKEH_POST_BLUR"
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragPostBlur

            float4 fragPostBlur(v2f_img i) : SV_Target
            {
                float2 tx = _MainTex_TexelSize.xy * 0.75;
                float4 c0 = tex2D(_MainTex, i.uv + float2( tx.x,  tx.y));
                float4 c1 = tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y));
                float4 c2 = tex2D(_MainTex, i.uv + float2( tx.x, -tx.y));
                float4 c3 = tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y));
                return (c0 + c1 + c2 + c3) * 0.25;
            }
            ENDCG
        }

        // Pass 3: FinalComposite (Sharp focal plane + silky bokeh + Bloom + Grading + Optional Focus Guide)
        Pass
        {
            Name "FINAL_COMPOSITE"
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragComposite

            fixed4 fragComposite(v2f_img i) : SV_Target
            {
                if (_Letterbox > 0.001 && (i.uv.y < _Letterbox || i.uv.y > 1.0 - _Letterbox))
                    return fixed4(0, 0, 0, 1);

                fixed4 col = tex2D(_MainTex, i.uv);
                float3 rgb = col.rgb;

                // Radial Chromatic Aberration (subtle lens fringing toward frame corners)
                if (_ChromaticAberration > 0.001)
                {
                    float2 dir = i.uv - 0.5;
                    float2 caOff = dir * (_ChromaticAberration * 0.0085);
                    rgb.r = tex2D(_MainTex, i.uv + caOff).r;
                    rgb.b = tex2D(_MainTex, i.uv - caOff).b;
                }

                // Crisp Clarity / Unsharp-Mask sharpening before bokeh blend
                if (_Sharpness > 0.001)
                {
                    float2 tx = _MainTex_TexelSize.xy;
                    float3 blur = (
                        tex2D(_MainTex, i.uv + float2( tx.x, 0)).rgb +
                        tex2D(_MainTex, i.uv + float2(-tx.x, 0)).rgb +
                        tex2D(_MainTex, i.uv + float2(0,  tx.y)).rgb +
                        tex2D(_MainTex, i.uv + float2(0, -tx.y)).rgb) * 0.25;
                    rgb = saturate(rgb + (rgb - blur) * (_Sharpness * 1.15));
                }

                float nearF = 0.0;
                float centerCoc = (_Bokeh > 0.001 || _FocusPeaking > 0.5) ? ComputeDofCoc(i.uv, nearF) : 0.0;

                if (_Bokeh > 0.001 && centerCoc > 0.02)
                {
                    float3 bokehRgb = tex2D(_BokehTex, i.uv).rgb;
                    float blend = smoothstep(0.02, 0.28, centerCoc) * saturate(_Bokeh);
                    rgb = lerp(rgb, bokehRgb, blend);
                }

                if (_Bloom > 0.001)
                {
                    float2 tx = _MainTex_TexelSize.xy;
                    float3 glow = 0;
                    float2 r1 = tx * 3.5;
                    float2 r2 = tx * 8.5;
                    glow += SampleBloomTap(i.uv + float2( r1.x,  r1.y));
                    glow += SampleBloomTap(i.uv + float2(-r1.x,  r1.y));
                    glow += SampleBloomTap(i.uv + float2( r1.x, -r1.y));
                    glow += SampleBloomTap(i.uv + float2(-r1.x, -r1.y));
                    glow += SampleBloomTap(i.uv + float2( r2.x,  0.0)) * 0.7;
                    glow += SampleBloomTap(i.uv + float2(-r2.x,  0.0)) * 0.7;
                    glow += SampleBloomTap(i.uv + float2( 0.0,  r2.y)) * 0.7;
                    glow += SampleBloomTap(i.uv + float2( 0.0, -r2.y)) * 0.7;
                    glow /= 6.8;
                    rgb += glow * (_Bloom * 0.65);
                }

                // Exposure (EV) & Color Temperature (Warm / Cool white balance)
                if (abs(_Exposure) > 0.001)
                    rgb *= exp2(_Exposure);

                if (abs(_Temperature) > 0.001)
                {
                    float3 warm = float3(1.12, 1.02, 0.86);
                    float3 cool = float3(0.86, 0.96, 1.14);
                    rgb *= (_Temperature > 0.0) ? lerp(float3(1,1,1), warm, _Temperature) : lerp(float3(1,1,1), cool, -_Temperature);
                }

                rgb = rgb * _Brightness * _Tint.rgb;
                rgb = (rgb - 0.5) * _Contrast + 0.5;

                float luma = Luma709(rgb);
                rgb = lerp(float3(luma, luma, luma), rgb, _Saturation);

                if (_Vignette > 0.001)
                {
                    float2 centered = (i.uv - 0.5) * 2.0;
                    float dist = dot(centered, centered);
                    float vig = saturate(1.0 - dist * _Vignette * 0.45);
                    rgb *= vig;
                }

                // Organic Film Grain
                if (_FilmGrain > 0.001)
                {
                    float2 seed = i.uv * _ScreenParams.xy + frac(_Time.y * 17.3) * 256.0;
                    float noise = frac(sin(dot(seed, float2(12.9898, 78.233))) * 43758.5453) - 0.5;
                    rgb += noise * (_FilmGrain * 0.11);
                }

                // Mirrorless camera Focus Plane Guide: green = sharp in-focus zone, cyan = near blur, magenta = far blur
                if (_FocusPeaking > 0.5)
                {
                    float inFocus = 1.0 - smoothstep(0.02, 0.25, centerCoc);
                    float3 guideTint = inFocus > 0.5
                        ? float3(0.25, 1.0, 0.45)
                        : (nearF > 0.05 ? float3(0.25, 0.85, 1.0) : float3(1.0, 0.35, 0.75));
                    rgb = lerp(rgb, guideTint, 0.24);
                }

                return fixed4(saturate(rgb), col.a);
            }
            ENDCG
        }
    }
}
