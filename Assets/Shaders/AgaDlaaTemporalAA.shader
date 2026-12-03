Shader "AgaViewer/DlaaTemporalAA"
{
    Properties
    {
        _MainTex ("Current Frame", 2D) = "black" {}
        _HistoryTex ("History Frame", 2D) = "black" {}
        _Jitter ("Subpixel Jitter", Vector) = (0,0,0,0)
        _Feedback ("History Weight", Range(0.0, 0.95)) = 0.86
        _Sharpness ("RCAS Sharpness", Range(0.0, 1.0)) = 0.35
        _ResetHistory ("Reset History", Float) = 0.0
    }

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: Temporal Resolve with Depth Reprojection + YCoCg Variance Clipping
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragResolve
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            sampler2D _HistoryTex;
            sampler2D _CameraDepthTexture;

            float4x4 _InvCurrVP;
            float4x4 _PrevVP;
            float4 _Jitter; // xy = UV offset
            float _Feedback;
            float _ResetHistory;

            float3 RGBToYCoCg(float3 c)
            {
                float y  =  0.25 * c.r + 0.50 * c.g + 0.25 * c.b;
                float co =  0.50 * c.r              - 0.50 * c.b;
                float cg = -0.25 * c.r + 0.50 * c.g - 0.25 * c.b;
                return float3(y, co, cg);
            }

            float3 YCoCgToRGB(float3 ycc)
            {
                float t = ycc.x - ycc.z;
                float r = t + ycc.y;
                float g = ycc.x + ycc.z;
                float b = t - ycc.y;
                return saturate(float3(r, g, b));
            }

            float2 ReprojectUV(float2 uv)
            {
                float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                #if defined(UNITY_REVERSED_Z)
                    float zNdc = rawDepth;
                    if (rawDepth <= 0.00001) return uv;
                #else
                    float zNdc = rawDepth * 2.0 - 1.0;
                    if (rawDepth >= 0.99999) return uv;
                #endif

                float2 ndcXY = uv * 2.0 - 1.0;
                #if UNITY_UV_STARTS_AT_TOP
                    ndcXY.y = -ndcXY.y;
                #endif

                float4 clipPos = float4(ndcXY, zNdc, 1.0);
                float4 worldPos = mul(_InvCurrVP, clipPos);
                worldPos /= max(abs(worldPos.w), 1e-5) * (worldPos.w < 0.0 ? -1.0 : 1.0);

                float4 prevClip = mul(_PrevVP, worldPos);
                if (prevClip.w <= 1e-5) return float2(-1.0, -1.0);

                float2 prevNdc = prevClip.xy / prevClip.w;
                #if UNITY_UV_STARTS_AT_TOP
                    prevNdc.y = -prevNdc.y;
                #endif
                return prevNdc * 0.5 + 0.5;
            }

            // 5-tap Catmull-Rom bicubic filter (eliminates generational bilinear blur in Shader TAA!)
            float3 SampleHistoryCatmullRom(sampler2D tex, float2 uv, float4 texelSize)
            {
                float2 position = uv * texelSize.zw;
                float2 centerPosition = floor(position - 0.5) + 0.5;
                float2 f = position - centerPosition;
                float2 f2 = f * f;
                float2 f3 = f * f2;

                float2 w0 = f2 - 0.5 * (f3 + f);
                float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
                float2 w3 = 0.5 * (f3 - f2);
                float2 w2 = 1.0 - w0 - w1 - w3;

                float2 w12 = w1 + w2;
                float2 tc0  = (centerPosition - 1.0) * texelSize.xy;
                float2 tc12 = (centerPosition + w2 / max(w12, 1e-5)) * texelSize.xy;
                float2 tc3  = (centerPosition + 2.0) * texelSize.xy;

                float3 result =
                    tex2D(tex, float2(tc12.x, tc0.y)).rgb  * (w12.x * w0.y) +
                    tex2D(tex, float2(tc0.x,  tc12.y)).rgb * (w0.x  * w12.y) +
                    tex2D(tex, float2(tc12.x, tc12.y)).rgb * (w12.x * w12.y) +
                    tex2D(tex, float2(tc3.x,  tc12.y)).rgb * (w3.x  * w12.y) +
                    tex2D(tex, float2(tc12.x, tc3.y)).rgb  * (w12.x * w3.y);

                float totalW = (w12.x * w0.y) + (w0.x * w12.y) + (w12.x * w12.y) + (w3.x * w12.y) + (w12.x * w3.y);
                return saturate(result / max(totalW, 1e-5));
            }

            fixed4 fragResolve(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float2 tx = _MainTex_TexelSize.xy;

                // Sample exact current texel center (avoid bilinear unjitter smear!)
                float3 curr = tex2D(_MainTex, uv).rgb;
                if (_ResetHistory > 0.5)
                    return fixed4(curr, 1.0);

                float2 prevUV = ReprojectUV(uv);
                if (prevUV.x < 0.0 || prevUV.x > 1.0 || prevUV.y < 0.0 || prevUV.y > 1.0)
                    return fixed4(curr, 1.0);

                // 3x3 neighborhood statistics in YCoCg space for crisp anti-ghosting variance clipping
                float3 m1 = 0;
                float3 m2 = 0;
                [unroll]
                for (int dy = -1; dy <= 1; dy++)
                {
                    [unroll]
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        float3 s = RGBToYCoCg(tex2D(_MainTex, uv + float2(dx, dy) * tx).rgb);
                        m1 += s;
                        m2 += s * s;
                    }
                }
                float3 mu = m1 / 9.0;
                float3 sigma = sqrt(max(0.0, m2 / 9.0 - mu * mu));
                float gamma = 0.92;
                float3 boxMin = mu - gamma * sigma;
                float3 boxMax = mu + gamma * sigma;

                float3 histRgb = SampleHistoryCatmullRom(_HistoryTex, prevUV, _MainTex_TexelSize);
                float3 histYcc = clamp(RGBToYCoCg(histRgb), boxMin, boxMax);
                float3 clampedHist = YCoCgToRGB(histYcc);

                // Reduce history weight cleanly when camera is orbiting
                float velocity = length((prevUV - uv) * _MainTex_TexelSize.zw);
                float dynFeedback = _Feedback * saturate(1.0 - velocity * 0.06);

                float3 resolved = lerp(curr, clampedHist, dynFeedback);
                return fixed4(resolved, 1.0);
            }
            ENDCG
        }

        // Pass 1: RCAS (Contrast-Adaptive Sharpening) for DLAA-style crisp anime detail reconstruction
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragSharpen
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _Sharpness;

            float Luma(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }

            fixed4 fragSharpen(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float2 tx = _MainTex_TexelSize.xy;

                float3 c = tex2D(_MainTex, uv).rgb;
                if (_Sharpness <= 0.001)
                    return fixed4(c, 1.0);

                float3 n = tex2D(_MainTex, uv + float2( 0,  tx.y)).rgb;
                float3 s = tex2D(_MainTex, uv + float2( 0, -tx.y)).rgb;
                float3 e = tex2D(_MainTex, uv + float2( tx.x, 0)).rgb;
                float3 w = tex2D(_MainTex, uv + float2(-tx.x, 0)).rgb;

                float lc = Luma(c);
                float ln = Luma(n), ls = Luma(s), le = Luma(e), lw = Luma(w);
                float minL = min(lc, min(min(ln, ls), min(le, lw)));
                float maxL = max(lc, max(max(ln, ls), max(le, lw)));

                // Contrast-adaptive weight prevents haloing on high-contrast black anime outlines
                float amp = saturate(min(minL, 1.0 - maxL) / max(maxL, 0.001));
                float weight = -0.18 * _Sharpness * sqrt(amp);

                float3 avg = (n + s + e + w);
                float3 sharp = (c + avg * weight) / max(1.0 + 4.0 * weight, 0.001);
                return fixed4(saturate(sharp), 1.0);
            }
            ENDCG
        }

        // Pass 2: Export single-sample hardware Depth for NVIDIA Native DLAA (NGX)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragDepth
            #include "UnityCG.cginc"

            sampler2D _CameraDepthTexture;

            float4 fragDepth(v2f_img i) : SV_Target
            {
                float d = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
                return float4(d, d, d, 1.0);
            }
            ENDCG
        }

        // Pass 3: Export pixel-space Motion Vectors for NVIDIA Native DLAA (NGX)
        // Combines Unity's native _CameraMotionVectorsTexture (skinned mesh motion) with exact camera reprojection!
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragMotion
            #include "UnityCG.cginc"

            sampler2D _CameraDepthTexture;
            sampler2D _CameraMotionVectorsTexture;
            float4 _MainTex_TexelSize;
            float4x4 _InvCurrVP;
            float4x4 _PrevVP;
            float _ResetHistory;

            float4 fragMotion(v2f_img i) : SV_Target
            {
                if (_ResetHistory > 0.5)
                    return float4(0.0, 0.0, 0.0, 0.0);

                float2 uv = i.uv;
                // Unity's _CameraMotionVectorsTexture stores (currUV - prevUV) in UV space.
                // NGX DLSS expects (prevPixel - currPixel) so -mvUV * resolution.
                float2 unityMv = tex2D(_CameraMotionVectorsTexture, uv).rg;
                float2 mvUv;
                if (dot(unityMv, unityMv) > 1e-10)
                {
                    mvUv = -unityMv;
                }
                else
                {
                    // Fallback to exact depth-based camera reprojection (handles custom shaders without a MotionVectors pass)
                    float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                    #if defined(UNITY_REVERSED_Z)
                        float zNdc = rawDepth;
                        if (rawDepth <= 0.00001) return float4(0.0, 0.0, 0.0, 0.0);
                    #else
                        float zNdc = rawDepth * 2.0 - 1.0;
                        if (rawDepth >= 0.99999) return float4(0.0, 0.0, 0.0, 0.0);
                    #endif

                    float2 ndcXY = uv * 2.0 - 1.0;
                    #if UNITY_UV_STARTS_AT_TOP
                        ndcXY.y = -ndcXY.y;
                    #endif

                    float4 clipPos = float4(ndcXY, zNdc, 1.0);
                    float4 worldPos = mul(_InvCurrVP, clipPos);
                    worldPos /= max(abs(worldPos.w), 1e-5) * (worldPos.w < 0.0 ? -1.0 : 1.0);

                    float4 prevClip = mul(_PrevVP, worldPos);
                    if (prevClip.w <= 1e-5) return float4(0.0, 0.0, 0.0, 0.0);

                    float2 prevNdc = prevClip.xy / prevClip.w;
                    #if UNITY_UV_STARTS_AT_TOP
                        prevNdc.y = -prevNdc.y;
                    #endif
                    float2 prevUv = prevNdc * 0.5 + 0.5;
                    mvUv = prevUv - uv;
                }

                // Convert UV delta to pixel delta (NGX convention: +X right, +Y down on D3D/Vulkan)
                float2 mvPx = mvUv * _MainTex_TexelSize.zw;
                #if UNITY_UV_STARTS_AT_TOP
                    mvPx.y = -mvPx.y;
                #endif
                return float4(mvPx.x, mvPx.y, 0.0, 0.0);
            }
            ENDCG
        }
    }
}
