#ifndef GPU_TERRAIN_INCLUDED
#define GPU_TERRAIN_INCLUDED

// GPU heightmap terrain (CDLOD), shared by Thermal/Terrain and ProceduralGeneration/GpuTerrainVisual.
// GpuTerrainRenderer draws one indexed grid per selected quadtree node, without vertex buffers: the vertex id picks the
// grid vertex, the instance id the node. The grid size, the vertex order and both structs must match GpuTerrainRenderer.
// Tiles sit in one of two pools: every tile has a low resolution slice in the base pool, the tiles near the streaming
// focus also a full resolution slice in the detail pool. Each node says which one it reads.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

#define TERRAIN_GRID 32

struct TerrainNode
{
    float2 origin;      // world xz of the node's north-west corner
    float2 size;        // world size along x and z
    float4 uvRect;      // xy: uv of the north-west corner in the tile's slices, zw: uv size (v goes south)
    float2 morph;       // camera distance where vertices start and finish moving onto the parent node's grid
    float slice;        // the tile's slice in the pool's height and class arrays
    float heightMip;    // height mip of the pool where one grid quad is one texel
    float pool;         // 1: detail pool (_TerrainHeights, _TerrainClassMap), 0: base pool (_TerrainBase*)
};

struct TerrainClass
{
    float4 propertyRect; // rectangle of the thermal property map (spritesheet) the class reads, xy: UV min, zw: UV size
    float windA;        // the surface group's numbers, as ThermalMaterial writes them
    float windB;
    float backside;
    float historyRow;
    float vapourDay;    // the surface group's vapour conductance by day and by night, m/s
    float vapourNight;
    float4 color;       // the visual pass's color
};

StructuredBuffer<TerrainNode> _TerrainNodes;
StructuredBuffer<TerrainClass> _TerrainClasses;
TEXTURE2D_ARRAY(_TerrainHeights);       // detail pool: metres, row 0 north
TEXTURE2D_ARRAY(_TerrainClassMap);      // detail pool: index into _TerrainClasses / 255
TEXTURE2D_ARRAY(_TerrainBaseHeights);   // base pool, the same at a lower resolution
TEXTURE2D_ARRAY(_TerrainBaseClassMap);
SAMPLER(sampler_TerrainLinearClamp);
float4 _TerrainParams;      // detail pool. x: height texels per side, y: class texels per side, z: class mip count, w: unity units per metre
float4 _TerrainBaseParams;  // base pool. x: height texels per side, y: class texels per side, z: class mip count
float4 _TerrainOffset;  // xyz: world offset of the whole terrain (the coordinator's position), w: earth radius in unity units, 0 = flat
float _TerrainPropertyTiling;   // repeats of a class's property rectangle per unity unit on the ground

struct TerrainVertex
{
    float3 positionWS;
    float2 uv;          // in the tile's slices
    float mip;          // height mip, continuous through the morph so the normal does not pop between levels
    uint node;
};

// Grid coordinates of a vertex id: (TERRAIN_GRID + 1)² surface vertices row by row from the north-west corner, then
// one skirt vertex under each edge vertex, clockwise from the north-west corner.
float2 TerrainGridVertex(uint vertexID, out float skirt)
{
    const uint side = TERRAIN_GRID + 1;
    if (vertexID < side * side)
    {
        skirt = 0;
        return float2(vertexID % side, vertexID / side);
    }
    skirt = 1;
    uint p = vertexID - side * side;
    uint edge = p / TERRAIN_GRID;
    float t = p % TERRAIN_GRID;
    if (edge == 0)
        return float2(t, 0);
    if (edge == 1)
        return float2(TERRAIN_GRID, t);
    if (edge == 2)
        return float2(TERRAIN_GRID - t, TERRAIN_GRID);
    return float2(0, TERRAIN_GRID - t);
}

// x: height texels per side, y: class texels per side, z: class mip count of the node's pool.
float3 TerrainPoolParams(TerrainNode node)
{
    return node.pool > 0.5 ? _TerrainParams.xyz : _TerrainBaseParams.xyz;
}

float TerrainHeightAt(TerrainNode node, float2 uv, float mip)
{
    float height = node.pool > 0.5
        ? SAMPLE_TEXTURE2D_ARRAY_LOD(_TerrainHeights, sampler_TerrainLinearClamp, uv, node.slice, mip).r
        : SAMPLE_TEXTURE2D_ARRAY_LOD(_TerrainBaseHeights, sampler_TerrainLinearClamp, uv, node.slice, mip).r;
    return height * _TerrainParams.w;
}

float2 TerrainUV(TerrainNode node, float2 grid)
{
    return node.uvRect.xy + grid / TERRAIN_GRID * node.uvRect.zw;
}

float3 TerrainPosition(TerrainNode node, float2 grid, float mip)
{
    float2 xz = node.origin + float2(grid.x, -grid.y) / TERRAIN_GRID * node.size;
    return float3(xz.x, TerrainHeightAt(node, TerrainUV(node, grid), mip), xz.y) + _TerrainOffset.xyz;
}

// How far the earth's surface falls below the camera's horizontal plane at a horizontal offset from the camera.
// The map stays flat (mercator xz are taken as distances along the ground), only the height bends:
// R (1 - cos(d / R)), written as 2R sin²(d / 2R) so float keeps its precision near the camera.
// Must match GpuTerrainRenderer.CurvatureDrop.
float TerrainCurvatureDrop(float2 fromEye)
{
    float radius = _TerrainOffset.w;
    if (radius <= 0)
        return 0;
    float s = sin(length(fromEye) / (2 * radius));
    return 2 * radius * s * s;
}

TerrainVertex TerrainVertexAt(uint vertexID, uint instanceID)
{
    TerrainNode node = _TerrainNodes[instanceID];
    float skirt;
    float2 grid = TerrainGridVertex(vertexID, skirt);

    // CDLOD morph: past morph.x the odd vertices slide onto their even neighbours, at morph.y the grid is the
    // parent's, so a node meets a coarser neighbour without cracks and the switch between levels does not pop.
    float eyeDistance = length(TerrainPosition(node, grid, node.heightMip) - _WorldSpaceCameraPos);
    float k = saturate((eyeDistance - node.morph.x) / (node.morph.y - node.morph.x));
    grid -= frac(grid * 0.5) * 2.0 * k;

    TerrainVertex v;
    v.mip = node.heightMip + k;
    v.uv = TerrainUV(node, grid);
    v.positionWS = TerrainPosition(node, grid, v.mip);
    // Skirts hang below the edges, they hide the gaps between tiles whose height maps differ at the border.
    v.positionWS.y -= skirt * 2.0 * max(node.size.x, node.size.y) / TERRAIN_GRID;
    // Earth curvature around this camera. The morph above stays on the flat distance, as the CPU's level selection.
    // Normals are not tilted, d / R is under half a degree within 50 km.
    v.positionWS.y -= TerrainCurvatureDrop(v.positionWS.xz - _WorldSpaceCameraPos.xz);
    v.node = instanceID;
    return v;
}

// Unit, world space. Central differences of the height map one texel either side at the vertex's mip, over the metres
// between them: the same at every level and stable while the camera moves, unlike ddx/ddy of the position.
float3 TerrainNormal(TerrainNode node, float2 uv, float mip)
{
    float texel = exp2(mip) / TerrainPoolParams(node).x;
    float west = TerrainHeightAt(node, uv - float2(texel, 0), mip);
    float east = TerrainHeightAt(node, uv + float2(texel, 0), mip);
    float north = TerrainHeightAt(node, uv - float2(0, texel), mip);
    float south = TerrainHeightAt(node, uv + float2(0, texel), mip);
    float2 tileSize = node.size / node.uvRect.zw;
    float dhdx = (east - west) / (2 * texel * tileSize.x);
    float dhdz = (north - south) / (2 * texel * tileSize.y);
    return normalize(float3(-dhdx, 1, -dhdz));
}

// The class under uv, unfiltered. The mip follows the screen footprint; GpuTerrainRenderer builds the class mips with
// the most common class of each 2x2 block, so far terrain keeps its dominant class instead of a blend of indices.
TerrainClass TerrainClassAt(TerrainNode node, float2 uv)
{
    float3 pool = TerrainPoolParams(node);
    float2 texel = uv * pool.y;
    float2 dx = ddx(texel);
    float2 dy = ddy(texel);
    float lod = 0.5 * log2(max(dot(dx, dx), dot(dy, dy)));
    int mip = (int)clamp(lod, 0, pool.z - 1);
    int size = max((int)pool.y >> mip, 1);
    int2 coord = clamp((int2)floor(texel / exp2(mip)), 0, size - 1);
    float index = node.pool > 0.5
        ? LOAD_TEXTURE2D_ARRAY_LOD(_TerrainClassMap, coord, (int)node.slice, mip).r
        : LOAD_TEXTURE2D_ARRAY_LOD(_TerrainBaseClassMap, coord, (int)node.slice, mip).r;
    return _TerrainClasses[(uint)(index * 255 + 0.5)];
}

// Where a terrain pixel reads its class's property rectangle, for SAMPLE_TEXTURE2D_LOD: the rectangle repeats over
// the ground every 1 / _TerrainPropertyTiling unity units, from the terrain's own origin so moving the coordinator does
// not slide it. textureSize is the sheet's texels, mipCount its mips.
// The mip follows the screen footprint of the unwrapped UV, so repeat seams and class borders do not pick a wrong one,
// but it stops where the rectangle is 2 texels wide: further mips would average neighbouring rectangles (the whole
// sheet at a distance) and every class would read the same. The UV is kept half a texel of that mip inside the
// rectangle, so the bilinear filter never reaches a neighbour either. lodBias makes the mip coarser (the normal map's
// mip bias), within the same limit. u grows towards world +x and v towards world +z, see TerrainTangentFrame.
float2 TerrainPropertyUV(TerrainClass surface, float3 positionWS, float2 textureSize, float mipCount, float lodBias, out float lod)
{
    float4 rect = surface.propertyRect;
    float2 ground = (positionWS.xz - _TerrainOffset.xz) * _TerrainPropertyTiling;
    float2 gradX = ddx(ground) * rect.zw * textureSize;
    float2 gradY = ddy(ground) * rect.zw * textureSize;
    float footprint = max(dot(gradX, gradX), dot(gradY, gradY));
    float rectTexels = max(min(rect.z * textureSize.x, rect.w * textureSize.y), 1);
    float maxLod = clamp(log2(rectTexels) - 1, 0, mipCount - 1);
    lod = clamp(0.5 * log2(max(footprint, 1e-12)) + lodBias, 0, maxLod);

    float2 inset = 0.5 * exp2(ceil(lod)) / textureSize;
    inset = min(inset, rect.zw * 0.5);
    float2 uv = rect.xy + frac(ground) * rect.zw;
    return clamp(uv, rect.xy + inset, rect.xy + rect.zw - inset);
}

// Tangent frame of the property UV on the terrain, world space: T along growing u (world +x), B along growing v
// (world +z), both on the surface of normal N (unit). A tangent space normal map's x and y follow them.
void TerrainTangentFrame(float3 N, out float3 T, out float3 B)
{
    // A wall facing east or west has no +x on its surface: fall back to the frame of +z there.
    float3 t = float3(1, 0, 0) - N * N.x;
    if (dot(t, t) < 1e-6)
    {
        B = normalize(float3(0, 0, 1) - N * N.z);
        T = cross(N, B);
        return;
    }
    T = normalize(t);
    B = cross(T, N);
}

#endif
