// SteamVR controller render models: their diffuse texture with soft fixed lighting, so the shape
// reads in any scene. No pipeline tags, so it works in URP and built-in.
Shader "Hidden/VREditor/ControllerModel"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
    }
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" }
        Cull Off
        ZWrite On

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _Color;

            struct appdata { float4 vertex : POSITION; float3 normal : NORMAL; float2 uv : TEXCOORD0; };
            struct v2f { float4 pos : SV_POSITION; float3 normal : TEXCOORD0; float2 uv : TEXCOORD1; };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.uv = v.uv;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 n = normalize(i.normal);
                // Key light from above, a little in front; plus ambient so the underside isn't black.
                float key = saturate(dot(n, normalize(float3(0.3, 1.0, 0.4))));
                float fill = saturate(dot(n, normalize(float3(-0.4, -0.2, -0.6)))) * 0.25;
                float3 c = tex2D(_MainTex, i.uv).rgb * _Color.rgb;
                return float4(c * (0.45 + 0.6 * key + fill), 1);
            }
            ENDCG
        }
    }
}
