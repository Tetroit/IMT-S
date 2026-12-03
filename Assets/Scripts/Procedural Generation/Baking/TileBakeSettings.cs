using System.Collections.Generic;
using UnityEngine;

namespace ProceduralGeneration.Baking
{
    /// <summary>
    /// Everything the tile bake (<see cref="TileBaker"/>) reads from the imagery: what is found where. How it looks
    /// (materials, meshes, sizes, draw distances) is a runtime setting and never needs a rebake.
    /// Each section has a stamp of the settings it depends on, so changing one rebakes only that section.
    /// </summary>
    [CreateAssetMenu(menuName = "Procedural Generation/Tile Bake Settings")]
    public class TileBakeSettings : ScriptableObject
    {
        [Header("Tiles")]
        [Tooltip("World seed, every tile gets its own seed derived from it and the tile coordinates.")]
        public int worldSeed;

        [Header("Terrain")]
        [Tooltip("Side of a tile's full resolution height map, power of 2.")]
        public int heightResolution = 256;
        [Tooltip("Side of a tile's full resolution class map, power of 2.")]
        public int classResolution = 1024;
        [Tooltip("Side of the height map kept for every tile in the area index, power of 2 from the GPU terrain grid size (32).")]
        public int baseHeightResolution = 64;
        [Tooltip("Side of the class map kept for every tile in the area index, power of 2.")]
        public int baseClassResolution = 128;
        [Tooltip("Agriculture colors are matched per block of this many pixels, power of 2.")]
        public int pixelStep = 8;
        [Tooltip("Segmentation id of agriculture pixels, they are split by the closest agriculture color.")]
        public int agricultureSegID = 7;
        [Tooltip("Agriculture pixels get the closest of these colors as their class. The GPU terrain's segmentation map gives them property map rectangles.")]
        public List<Color32> agricultureColors = new List<Color32>();

        [Header("Houses")]
        [Tooltip("Segmentation id of building pixels.")]
        public int buildingSegID = 8;
        [Tooltip("Houses with a smaller area than this, in square metres, are discarded as noise.")]
        [Min(0f)]
        public float minHouseArea = 100f;
        [Tooltip("Diagonal pixels count as adjacent (8-connectivity), otherwise only edges do (4-connectivity).")]
        public bool diagonalAdjacency;

        [Header("Trees")]
        [Tooltip("Segmentation id of forest pixels.")]
        public int forestSegID = 5;
        [Tooltip("Minimum distance between two trees, in metres.")]
        [Min(0.01f)]
        public float treeRadius = 7f;
        [Tooltip("Trees closer than this to another segment are rejected, in metres. 0 disables.")]
        [Min(0f)]
        public float treeMargin = 2f;
        [Tooltip("Candidates tried around each tree before it is retired (Bridson's k).")]
        [Range(1, 64)]
        public int treeMaxAttempts = 30;
        [Tooltip("Tiles with a lower zoom (larger tiles) get no trees.")]
        public int treeMinTileZoom = 13;
        [Tooltip("Trees are stored in this many x this many cells per tile, so the runtime can bring them in cell by cell.")]
        [Range(1, 64)]
        public int treeCellGrid = 16;

        [Header("Roads")]
        [Tooltip("Segmentation id of road pixels.")]
        public int roadSegID = 4;
        [Tooltip("Douglas-Peucker epsilon in metres. Higher = straighter/fewer points.")]
        public float roadSimplifyEpsilon = 1.5f;
        [Tooltip("Dangling dead-end edges shorter than this (metres) are pruned. 0 disables.")]
        public float roadMinSpurLength = 5f;
        [Tooltip("Disconnected road networks with a total length below this (metres) are pruned.")]
        public float roadMinSubgraphSize = 500f;
        [Tooltip("Junction nodes closer than this (metres) are merged into one. 0 disables.")]
        public float roadJunctionMergeRadius = 5f;
        [Tooltip("Minimum 0-1 match score to bridge two dangling road ends across a gap. 0 disables reconnection.")]
        [Range(0f, 1f)]
        public float roadReconnectMinScore = 0.1f;
        [Tooltip("How large bridged gaps can be, as a multiple of the length of the roads they join.")]
        [Min(0f)]
        public float roadReconnectMaxDistanceFac = 20f;
        [Tooltip("Chaikin corner-cutting passes per road. 0 = no smoothing.")]
        [Range(0, 4)]
        public int roadSmoothingIterations = 1;
        [Tooltip("Chaikin cut ratio per iteration.")]
        [Range(0.01f, 0.49f)]
        public float roadSmoothingStrength = 0.323f;

        private void OnValidate()
        {
            heightResolution = Mathf.ClosestPowerOfTwo(Mathf.Clamp(heightResolution, GpuTerrainRenderer.GridSize, 4096));
            classResolution = Mathf.ClosestPowerOfTwo(Mathf.Clamp(classResolution, 1, 8192));
            baseHeightResolution = Mathf.ClosestPowerOfTwo(Mathf.Clamp(baseHeightResolution, GpuTerrainRenderer.GridSize, heightResolution));
            baseClassResolution = Mathf.ClosestPowerOfTwo(Mathf.Clamp(baseClassResolution, 1, classResolution));
            pixelStep = Mathf.ClosestPowerOfTwo(Mathf.Clamp(pixelStep, 1, 256));
        }

        /// <summary>Seed of a tile, from the world seed and the tile coordinates.</summary>
        public int TileSeed(TileBounds key) => NoiseUtils.HashCoords(key.x, key.y, NoiseUtils.HashCoords(key.zoom, 0, worldSeed));

        // Stamps, a section is rebaked when its stamp changes. Bump the leading constant when the algorithm changes.

        public ulong TerrainStamp()
        {
            var hash = new StableHash().Add(1).Add(heightResolution).Add(classResolution).Add(pixelStep).Add(agricultureSegID);
            hash = hash.Add(agricultureColors.Count);
            foreach (var color in agricultureColors)
                hash = hash.Add(color.r).Add(color.g).Add(color.b);
            return hash.value;
        }

        /// <summary>The base level is made from the terrain section, so it depends on it too.</summary>
        public ulong BaseStamp() => new StableHash().Add(1).Add(TerrainStamp()).Add(baseHeightResolution).Add(baseClassResolution).value;

        public ulong HouseStamp() => new StableHash().Add(1).Add(worldSeed).Add(buildingSegID).Add(minHouseArea).Add(diagonalAdjacency).value;

        /// <summary>Trees avoid houses, so they depend on the house settings too.</summary>
        public ulong TreeStamp() => new StableHash().Add(1).Add(HouseStamp()).Add(worldSeed).Add(forestSegID).Add(treeRadius)
            .Add(treeMargin).Add(treeMaxAttempts).Add(treeMinTileZoom).Add(treeCellGrid).value;

        public ulong RoadStamp() => new StableHash().Add(1).Add(roadSegID).Add(roadSimplifyEpsilon).Add(roadMinSpurLength)
            .Add(roadMinSubgraphSize).Add(roadJunctionMergeRadius).Add(roadReconnectMinScore).Add(roadReconnectMaxDistanceFac)
            .Add(roadSmoothingIterations).Add(roadSmoothingStrength).value;
    }
}
