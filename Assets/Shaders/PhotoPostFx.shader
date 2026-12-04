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
    float4 _Tint;

    // GakuMas CEDEC2024 / VL/PostEffect/DOF range-based Background CoC:
    // Keeps the entire character in sharp focus around _FocusDist while smoothly blurring the background.
    float ComputeBgCoc(float2 uv)
    {
        float2 duv = uv;
        #if UNITY_UV_STARTS_AT_TOP
        if (_MainTex_TexelSize.y < 0.0)
            duv.y = 1.0 - duv.y;
        #endif
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, duv);
        float eyeDepth = LinearEyeDepth(rawDepth);
        float startDist = max(_FocusDist + 0.95, 1.6);
        float endDist = startDist + 5.5;
        return smoothstep(startDist, endDist, eyeDepth);
    }

    float Luma709(float3 c)
    {
        return dot(c, float3(0.2126, 0.7152, 0.0722));
    }

    float3 SampleBloomTap(float2 uv)
    {
        float3 s = tex2D(_MainTex, uv).rgb;
        float l = Luma709(s);
        // High-knee crisp Bloom + subtle GakuMas Diffusion soft idol glow
        float hiBloom = smoothstep(0.90, 1.15, l);
        float diffusion = smoothstep(0.58, 0.96, l) * 0.22;
        return s * (hiBloom + diffusion);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: BokehPrefilter (Half-res CoC + highlight "玉ボケ" pre-weighting; foreground = 0 weight)
        Pass
        {
            Name "BOKEH_PREFILTER"
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragPrefilter

            float4 fragPrefilter(v2f_img i) : SV_Target
            {
                float3 rgb = tex2D(_MainTex, i.uv).rgb;
                float coc = ComputeBgCoc(i.uv);
                float hiBoost = 1.0 + smoothstep(0.72, 1.05, Luma709(rgb)) * 0.65;
                return float4(rgb * (coc * hiBoost), coc);
            }
            ENDCG
        }

        // Pass 1: BokehBlur (Half-res 16-tap Vogel-spiral disc bokeh gather with foreground rejection)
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
                float radius = centerCoc * _Bokeh * 11.0;
                float3 acc = center.rgb;
                float wSum = centerCoc;

                // 16-tap golden-angle Vogel spiral for smooth circular "玉ボケ" discs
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

        // Pass 3: FinalComposite (Sharp actress + silky BG bokeh + Bloom/Diffusion + Color Grading)
        Pass
        {
            Name "FINAL_COMPOSITE"
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragComposite

            fixed4 fragComposite(v2f_img i) : SV_Target
            {
                fixed4 col = tex2D(_MainTex, i.uv);
                float3 rgb = col.rgb;

                if (_Bokeh > 0.001)
                {
                    float centerCoc = ComputeBgCoc(i.uv);
                    if (centerCoc > 0.02)
                    {
                        float3 bokehRgb = tex2D(_BokehTex, i.uv).rgb;
                        float blend = smoothstep(0.02, 0.28, centerCoc) * saturate(_Bokeh);
                        rgb = lerp(rgb, bokehRgb, blend);
                    }
                }

                // Soft dreamy highlight Bloom + GakuMas Diffusion idol glow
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

                rgb = rgb * _Brightness * _Tint.rgb;

                // Contrast around mid-gray
                rgb = (rgb - 0.5) * _Contrast + 0.5;

                // Saturation (Rec.709 luminance)
                float luma = Luma709(rgb);
                rgb = lerp(float3(luma, luma, luma), rgb, _Saturation);

                // Vignette (BattleSnapMode.PostFx.Vignette)
                if (_Vignette > 0.001)
                {
                    float2 centered = (i.uv - 0.5) * 2.0;
                    float dist = dot(centered, centered);
                    float vig = saturate(1.0 - dist * _Vignette * 0.45);
                    rgb *= vig;
                }

                return fixed4(saturate(rgb), col.a);
            }
            ENDCG
        }
    }
}
