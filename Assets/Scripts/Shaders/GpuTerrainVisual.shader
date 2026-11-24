// What cameras on the visual renderers (and the scene view) see of GpuTerrainRenderer's terrain: the same geometry as
// Thermal/Terrain (GpuTerrain.hlsl), each terrain class in its segmentation color, lit by the main light.
Shader "ProceduralGeneration/GpuTerrainVisual"
{
    Properties
    {
        _Ambient ("Ambient", Range(0, 1)) = 0.35
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry"
        }

        HLSLINCLUDE
        #include "Assets/Scripts/Shaders/GpuTerrain.hlsl"
        ENDHLSL

        Pass
        {
            Name "Forward"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            float _Ambient;

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float mip : TEXCOORD1;
                nointerpolation uint node : TEXCOORD2;
            };

            Varyings vert(uint vertexID : SV_VertexID, uint instanceID : SV_InstanceID)
            {
                TerrainVertex v = TerrainVertexAt(vertexID, instanceID);
                Varyings OUT;
                OUT.positionCS = TransformWorldToHClip(v.positionWS);
                OUT.uv = v.uv;
                OUT.mip = v.mip;
                OUT.node = v.node;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                TerrainNode node = _TerrainNodes[IN.node];
                float3 normal = TerrainNormal(node, IN.uv, IN.mip);
                Light light = GetMainLight();
                float diffuse = saturate(dot(normal, light.direction));
                float3 color = TerrainClassAt(node, IN.uv).color.rgb * (_Ambient + (1 - _Ambient) * diffuse * light.color);
                return half4(color, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ColorMask R

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag

            float4 vert(uint vertexID : SV_VertexID, uint instanceID : SV_InstanceID) : SV_POSITION
            {
                return TransformWorldToHClip(TerrainVertexAt(vertexID, instanceID).positionWS);
            }

            half frag() : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }
    }
}
