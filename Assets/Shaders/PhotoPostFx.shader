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

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            sampler2D _CameraDepthTexture;
            float _Brightness;
            float _Contrast;
            float _Saturation;
            float _Vignette;
            float _Bloom;
            float _Bokeh;
            float _FocusDist;
            float4 _Tint;

            float3 SampleBloomTap(float2 uv)
            {
                float3 s = tex2D(_MainTex, uv).rgb;
                float l = dot(s, float3(0.2126, 0.7152, 0.0722));
                // High knee threshold so white outfits, faces, and whiteboards never wash out
                float knee = smoothstep(0.90, 1.15, l);
                return s * knee;
            }

            // GakuMas CEDEC2024 custom range-based Background DOF ("内製DOF・玉ボケ"):
            // Keeps the entire character in sharp focus around _FocusDist while softly blurring the background!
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

            fixed4 frag(v2f_img i) : SV_Target
            {
                fixed4 col = tex2D(_MainTex, i.uv);
                float3 rgb = col.rgb;

                // Optional GakuMas Custom Background Bokeh DOF (only blurs pixels behind the actress)
                if (_Bokeh > 0.001)
                {
                    float centerCoc = ComputeBgCoc(i.uv);
                    if (centerCoc > 0.02)
                    {
                        float2 tx = _MainTex_TexelSize.xy;
                        float radius = centerCoc * _Bokeh * 6.5;
                        static const float2 kDisc[12] = {
                            float2( 1.00,  0.00), float2( 0.50,  0.866), float2(-0.50,  0.866),
                            float2(-1.00,  0.00), float2(-0.50, -0.866), float2( 0.50, -0.866),
                            float2( 0.45,  0.26), float2( 0.00,  0.52),  float2(-0.45,  0.26),
                            float2(-0.45, -0.26), float2( 0.00, -0.52),  float2( 0.45, -0.26)
                        };
                        float3 acc = rgb;
                        float wSum = 1.0;
                        [unroll]
                        for (int k = 0; k < 12; k++)
                        {
                            float2 suv = i.uv + kDisc[k] * tx * radius;
                            // Reject foreground character taps so the actress's crisp silhouette never bleeds into BG
                            float tapCoc = ComputeBgCoc(suv);
                            float w = smoothstep(0.05, 0.25, tapCoc);
                            float3 s = tex2D(_MainTex, suv).rgb;
                            // Subtle dreamy bokeh highlight weighting ("玉ボケ")
                            float hiBoost = 1.0 + smoothstep(0.75, 1.05, dot(s, float3(0.2126, 0.7152, 0.0722))) * 0.45;
                            acc += s * (w * hiBoost);
                            wSum += w * hiBoost;
                        }
                        rgb = acc / wSum;
                    }
                }

                // Soft dreamy highlight bloom (ideal for Gakuen Idolmaster studio glow)
                if (_Bloom > 0.001)
                {
                    float2 tx = _MainTex_TexelSize.xy;
                    float3 glow = 0;
                    // Two-ring 8-tap soft highlight gather
                    float2 r1 = tx * 3.5;
                    float2 r2 = tx * 8.0;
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
                float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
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
