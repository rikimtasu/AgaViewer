Shader "AgaViewer/SimpleGlasses"
{
    Properties
    {
        _Matcap ("Matcap", 2D) = "black" {}
        _GradTex ("Grad Tex", 2D) = "white" {}
        _Cutoff ("Cutoff", Range(0,1)) = 1
        _GlassColor ("Glass Color", Color) = (0.85,0.92,1,0.08)
        _MatcapCol ("Matcap Color", Color) = (1,1,1,1)
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent+25" "IgnoreProjector"="True" }

        Pass
        {
            Cull Off
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _Matcap;
            sampler2D _GradTex;
            float4 _GradTex_ST;
            float4 _GlassColor;
            float4 _MatcapCol;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos      : SV_POSITION;
                float2 uv       : TEXCOORD0;
                float2 matcapUV : TEXCOORD1;
                float3 worldN   : TEXCOORD2;
                float3 viewDir  : TEXCOORD3;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _GradTex);
                float3 wn = UnityObjectToWorldNormal(v.normal);
                o.worldN = wn;
                o.viewDir = _WorldSpaceCameraPos.xyz - wp.xyz;
                float3 vn = normalize(mul((float3x3)UNITY_MATRIX_V, wn));
                o.matcapUV = vn.xy * 0.5 + 0.5;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 grad = tex2D(_GradTex, i.uv);
                fixed4 mc = tex2D(_Matcap, i.matcapUV);

                float3 N = normalize(i.worldN);
                float3 V = normalize(i.viewDir);
                float fresnel = pow(1.0 - saturate(abs(dot(N, V))), 3.0);

                // Clear lenses in AGA use low _GlassColor.a (e.g. 0.03) + bright _Matcap diagonal reflection;
                // Sunglasses / tinted visors use higher _GlassColor.a and/or darker _GradTex.
                float3 tintCol = _GlassColor.rgb * grad.rgb;
                float baseAlpha = saturate(_GlassColor.a * grad.a);

                float3 reflCol = mc.rgb * _MatcapCol.rgb;
                float reflLuma = dot(reflCol, float3(0.299, 0.587, 0.114));
                float reflAlpha = saturate(reflLuma * 0.55 + fresnel * 0.14);

                float outAlpha = saturate(baseAlpha + reflAlpha * (1.0 - baseAlpha));
                float3 finalCol = lerp(tintCol, reflCol + tintCol * 0.35, saturate(reflAlpha / max(outAlpha, 1e-4)));
                return fixed4(saturate(finalCol), outAlpha);
            }
            ENDCG
        }
    }
}
