// What cameras on the visual renderers (and the scene view) see of GpuTerrainRenderer's terrain: the same geometry as
// Thermal/Terrain (GpuTerrain.hlsl), each terrain class in its segmentation color, lit by the main light with the
// normal the thermal camera uses. GpuTerrainRenderer's Visual View (_TerrainView) switches to debug views of that
// normal and of the property UV. The thermal material's maps come with GpuTerrainRenderer's property block.
Shader "ProceduralGeneration/GpuTerrainVisual"
{
    Properties
    {
        _Ambient ("Ambient", Range(0, 1)) = 0.35
        // Set by GpuTerrainRenderer: 0 lit, 1 normals, 2 height map normals, 3 property UV.
        [HideInInspector] _TerrainView ("View", Float) = 0
        [HideInInspector][NoScaleOffset] _ThermalNormalMap ("Normal Map (thermal copy)", 2D) = "bump" {}
        [HideInInspector] _ThermalNormalStrength ("Normal Map On", Float) = 0
        [HideInInspector] _ThermalNormalMipBias ("Normal Mip Bias", Float) = 0
        [HideInInspector] _ThermalMapST ("Map Tiling (xy) and Offset (zw)", Vector) = (1, 1, 0, 0)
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
            float _TerrainView;
            TEXTURE2D(_ThermalNormalMap);
            SAMPLER(sampler_ThermalNormalMap);
            float _ThermalNormalStrength;
            float _ThermalNormalMipBias;
            float4 _ThermalMapST;

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float2 uv : TEXCOORD1;
                float mip : TEXCOORD2;
                nointerpolation uint node : TEXCOORD3;
            };

            Varyings vert(uint vertexID : SV_VertexID, uint instanceID : SV_InstanceID)
            {
                TerrainVertex v = TerrainVertexAt(vertexID, instanceID);
                Varyings OUT;
                OUT.positionCS = TransformWorldToHClip(v.positionWS);
                OUT.positionWS = v.positionWS;
                OUT.uv = v.uv;
                OUT.mip = v.mip;
                OUT.node = v.node;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                TerrainNode node = _TerrainNodes[IN.node];
                TerrainClass surface = TerrainClassAt(node, IN.uv);
                float3 heightNormal = TerrainNormal(node, IN.uv, IN.mip);
                if (_TerrainView > 1.5 && _TerrainView < 2.5)
                    return half4(heightNormal * 0.5 + 0.5, 1);

                if (_TerrainView > 2.5)
                {
                    uint width, height, mipCount;
                    _ThermalNormalMap.GetDimensions(0, width, height, mipCount);
                    float lod;
                    float2 uv = TerrainPropertyUV(surface, IN.positionWS, float2(width, height), mipCount, 0, lod);
                    return half4(frac(uv * _ThermalMapST.xy + _ThermalMapST.zw), 0, 1);
                }

                // The thermal camera's normal (Thermal/Terrain), unit here: its length only matters to the thermal
                // camera's averaging over the mips.
                float3 normal = heightNormal;
                if (_ThermalNormalStrength > 0)
                    normal = normalize(TerrainBentNormal(surface, heightNormal, IN.positionWS,
                                                         TEXTURE2D_ARGS(_ThermalNormalMap, sampler_ThermalNormalMap),
                                                         _ThermalMapST, _ThermalNormalMipBias));
                if (_TerrainView > 0.5)
                    return half4(normal * 0.5 + 0.5, 1);

                Light light = GetMainLight();
                float diffuse = saturate(dot(normal, light.direction));
                float3 color = surface.color.rgb * (_Ambient + (1 - _Ambient) * diffuse * light.color);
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
