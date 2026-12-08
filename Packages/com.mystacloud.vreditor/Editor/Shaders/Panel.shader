// VR panels: the panel's RenderTexture, unlit. No pipeline tags, so it works in URP and built-in.
Shader "Hidden/VREditor/Panel"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _FlipY ("Flip Y", Float) = 0
        _Visible ("Visible top fraction", Float) = 1
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src blend", Float) = 1
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst blend", Float) = 0
        _ZWrite ("ZWrite", Float) = 1
    }
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" }
        Cull Off
        ZWrite [_ZWrite]
        // Opaque by default; translucent panels (the radial menu) use premultiplied alpha: UI Toolkit draws
        // into a transparent target, so its colours are already multiplied by their alpha.
        Blend [_SrcBlend] [_DstBlend]

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _FlipY;
            float _Visible;

            struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                // The quad may show only the panel's top part: map its v onto that part.
                float pv = 1 - _Visible + v.uv.y * _Visible;
                o.uv = float2(v.uv.x, _FlipY > 0.5 ? 1 - pv : pv);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                return tex2D(_MainTex, i.uv);
            }
            ENDCG
        }
    }
}
