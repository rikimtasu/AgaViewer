Shader "AgaViewer/Alice_FX_Standard"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _Color ("Color", Color) = (1, 1, 1, 1)
        _TintColor ("Tint Color", Color) = (1, 1, 1, 1)
        _AddColor ("Add Color", Color) = (0, 0, 0, 0)
        _EmissionColor ("Emission Color", Color) = (0, 0, 0, 0)
        _ScrSpd ("UV Scroll Speed", Vector) = (0, 0, 0, 0)
        _Intensity ("Intensity", Range(0.1, 4.0)) = 1.25
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 1
    }

    SubShader
    {
        Tags { "Queue"="Transparent+10" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        Lighting Off
        Blend [_SrcBlend] [_DstBlend]

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            fixed4 _TintColor;
            fixed4 _AddColor;
            fixed4 _EmissionColor;
            float4 _ScrSpd;
            float _Intensity;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                fixed4 color : COLOR;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                fixed4 color : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex) + _ScrSpd.xy * _Time.y;
                o.color = v.color;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 tex = tex2D(_MainTex, i.uv);
                fixed4 tint = _Color * _TintColor * i.color;
                fixed3 rgb = tex.rgb * tint.rgb * _Intensity + (_AddColor.rgb + _EmissionColor.rgb) * tex.a;
                fixed a = saturate(tex.a * tint.a);
                return fixed4(rgb, a);
            }
            ENDCG
        }
    }
    FallBack Off
}
