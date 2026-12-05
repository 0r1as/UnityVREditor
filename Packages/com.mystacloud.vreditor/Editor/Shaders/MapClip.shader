// Map view: flat colour with simple top-down shading, clipped to the map box.
// No pipeline tags, so it renders in URP, HDRP-less projects and the built-in pipeline alike.
Shader "Hidden/VREditor/MapClip"
{
    Properties
    {
        _Color ("Color", Color) = (0.8, 0.8, 0.8, 1)
    }
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" }
        Cull Off
        ZWrite On
        ZTest LEqual

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float4 _Color;
            float4x4 _VREMapWorldToBox; // world -> map box, box spans -0.5..0.5 on each axis

            struct appdata { float4 vertex : POSITION; float3 normal : NORMAL; };
            struct v2f { float4 pos : SV_POSITION; float3 worldPos : TEXCOORD0; float3 normal : TEXCOORD1; };

            v2f vert(appdata v)
            {
                v2f o;
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.pos = UnityWorldToClipPos(o.worldPos);
                o.normal = UnityObjectToWorldNormal(v.normal);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 p = abs(mul(_VREMapWorldToBox, float4(i.worldPos, 1)).xyz);
                clip(0.5 - max(p.x, max(p.y, p.z)));
                float light = 0.55 + 0.45 * abs(dot(normalize(i.normal), normalize(float3(0.3, 1, 0.2))));
                return float4(_Color.rgb * light, 1);
            }
            ENDCG
        }
    }
}
