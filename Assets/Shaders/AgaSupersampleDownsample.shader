Shader "AgaViewer/SupersampleDownsample"
{
    Properties
    {
        _MainTex ("Source", 2D) = "black" {}
        _Scale ("Render Scale", Float) = 1.0
        _Sharpness ("Sharpness", Float) = 0.0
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
            float4 _MainTex_TexelSize; // (1/w, 1/h, w, h)
            float _Scale;
            float _Sharpness;

            fixed4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float2 tx = _MainTex_TexelSize.xy;

                if (_Scale <= 1.01)
                    return tex2D(_MainTex, uv);

                // High-quality 4x4 (16-tap) box/Gaussian supersample resolve for 2.5x - 4.0x SSAA
                // so every sub-pixel contributes to final anti-aliasing instead of bilinear skipping 75% of samples.
                if (_Scale > 2.25)
                {
                    float stepMul = _Scale * 0.25; // covers the full source footprint of 1 screen pixel
                    float4 acc = 0;
                    float wSum = 0;
                    static const float offs[4] = { -1.5, -0.5, 0.5, 1.5 };
                    static const float wts[4]  = { 0.85, 1.15, 1.15, 0.85 };
                    [unroll]
                    for (int y = 0; y < 4; y++)
                    {
                        [unroll]
                        for (int x = 0; x < 4; x++)
                        {
                            float w = wts[x] * wts[y];
                            float2 sampleUv = uv + float2(offs[x], offs[y]) * tx * stepMul;
                            acc += tex2D(_MainTex, sampleUv) * w;
                            wSum += w;
                        }
                    }
                    return acc / wSum;
                }

                // Crisp 4-tap rotated-grid supersample resolve for 1.25x - 2.0x SSAA
                float r = _Scale * 0.25;
                float4 c0 = tex2D(_MainTex, uv + float2(-r, -r) * tx);
                float4 c1 = tex2D(_MainTex, uv + float2( r, -r) * tx);
                float4 c2 = tex2D(_MainTex, uv + float2(-r,  r) * tx);
                float4 c3 = tex2D(_MainTex, uv + float2( r,  r) * tx);
                return (c0 + c1 + c2 + c3) * 0.25;
            }
            ENDCG
        }
    }
}
