Shader "AgaViewer/PhotoPostFx"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Brightness ("Brightness", Float) = 1.0
        _Contrast ("Contrast", Float) = 1.0
        _Saturation ("Saturation", Float) = 1.0
        _Vignette ("Vignette", Float) = 0.0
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
            float _Brightness;
            float _Contrast;
            float _Saturation;
            float _Vignette;
            float4 _Tint;

            fixed4 frag(v2f_img i) : SV_Target
            {
                fixed4 col = tex2D(_MainTex, i.uv);
                float3 rgb = col.rgb * _Brightness * _Tint.rgb;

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
