using System;
using System.Collections.Generic;
using System.IO;
using ProceduralGeneration.ImageProcessing;
using ProceduralGeneration.SatContext;
using UnityEngine;

namespace ProceduralGeneration.Baking
{
    /// <summary>What <see cref="TileBaker.BakeTile"/> did to one tile.</summary>
    public sealed class TileBakeResult
    {
        public TileBounds key;
        public string path;
        /// <summary>Sections rebuilt, the others were up to date.</summary>
        public readonly List<TileSectionId> baked = new List<TileSectionId>();
        public readonly List<TileSectionId> removed = new List<TileSectionId>();
        /// <summary>Sections that could not be built, the tile was saved without them.</summary>
        public readonly List<string> warnings = new List<string>();
        public int houseCount = -1;
        public int treeCount = -1;
        public int roadEdgeCount = -1;
        public long fileBytes;
        /// <summary>Set when nothing could be baked.</summary>
        public string error;

        public bool changed => baked.Count > 0 || removed.Count > 0;
    }

    /// <summary>
    /// Turns the downloaded files of a tile (<see cref="TileSource"/>) into its <see cref="TileFile"/>, offline: no
    /// scene, no generator components and no Unity space, everything is found in segmentation pixels and stored as
    /// tile fractions and metres (see <see cref="TileSections"/>). Only sections whose stamp (inputs and
    /// <see cref="TileBakeSettings"/>) changed are rebuilt, the others are copied from the existing file.
    /// </summary>
    public static class TileBaker
    {
        public const string TilesFolder = "tiles";
        public const string TileExtension = ".tile";

        public static string TilePath(string bakedRoot, TileBounds key) =>
            Path.Combine(bakedRoot, TilesFolder, $"{key.zoom}-{key.x}-{key.y}{TileExtension}");

        /// <summary>
        /// Bakes the stale sections of <paramref name="source"/>'s tile into <paramref name="bakedRoot"/>.
        /// Main thread only when the terrain needs the color image (agriculture colors), see
        /// <see cref="TileSource.CreateAgricultureMatcher"/>.
        /// </summary>
        /// <param name="force">Rebuilds every section even if its stamp is current.</param>
        public static TileBakeResult BakeTile(TileSource source, TileBakeSettings settings, string bakedRoot, bool force)
        {
            var result = new TileBakeResult { key = source.key, path = TilePath(bakedRoot, source.key) };

            TileFile file = null;
            if (!force)
            {
                if (TileFile.TryRead(result.path, out var existing, out string readError))
                {
                    // A tile whose imagery moved is baked from scratch.
                    if (existing.key.Equals(source.key) && SameBounds(existing.mercatorBounds, source.mercatorBounds))
                        file = existing;
                }
                else if (readError != null)
                {
                    result.warnings.Add($"{readError}, baking from scratch");
                }
            }
            file ??= new TileFile(source.key, source.mercatorBounds);

            int tileSeed = settings.TileSeed(source.key);
            bool agriculture = settings.agricultureColors.Count > 0;
            string[] terrainInputs = agriculture
                ? new[] { source.metadataPath, source.segmentationPath, source.heightPath, source.colorPath }
                : new[] { source.metadataPath, source.segmentationPath, source.heightPath };
            ulong terrainStamp = Combine(settings.TerrainStamp(), source.InputStamp(terrainInputs));
            ulong baseStamp = Combine(settings.BaseStamp(), terrainStamp);
            ulong houseStamp = Combine(settings.HouseStamp(), source.InputStamp(source.metadataPath, source.segmentationPath, source.heightPath));
            ulong treeStamp = Combine(settings.TreeStamp(), houseStamp);
            ulong roadStamp = Combine(settings.RoadStamp(), source.InputStamp(source.metadataPath, source.segmentationPath));

            bool needTerrain = force || !file.IsCurrent(TileSectionId.Terrain, TileSections.TerrainVersion, terrainStamp);
            bool needBase = force || needTerrain || !file.IsCurrent(TileSectionId.Base, TileSections.BaseVersion, baseStamp);
            bool needHouses = force || !file.IsCurrent(TileSectionId.Houses, TileSections.HousesVersion, houseStamp);
            bool allowsTrees = source.key.zoom >= settings.treeMinTileZoom;
            bool needTrees = allowsTrees && (force || !file.IsCurrent(TileSectionId.Trees, TileSections.TreesVersion, treeStamp));
            bool needRoads = force || !file.IsCurrent(TileSectionId.Roads, TileSections.RoadsVersion, roadStamp);

            // Terrain, and its base level made from what the terrain section decodes to, so the runtime's mips match.
            GpuTerrainTileData terrain = null;
            if (needTerrain)
            {
                AgricultureMatcher matcher = source.CreateAgricultureMatcher(settings.agricultureColors.ToArray());
                if (agriculture && !matcher.enabled)
                    result.warnings.Add("color image could not be read, agriculture uses the segment class");
                var built = GpuTerrainTileData.Build(source.segmentation, source.heightmap, settings.heightResolution,
                    settings.classResolution, matcher, settings.agricultureSegID, settings.pixelStep, out string error);
                if (built == null)
                {
                    result.warnings.Add($"terrain: {error}");
                    file.Remove(TileSectionId.Terrain);
                    file.Remove(TileSectionId.Base);
                    needBase = false;
                }
                else
                {
                    byte[] payload = TileSections.EncodeTerrain(built);
                    file.Put(TileSectionId.Terrain, TileSections.TerrainVersion, terrainStamp, payload);
                    result.baked.Add(TileSectionId.Terrain);
                    terrain = TileSections.DecodeTerrain(payload);
                }
            }
            if (needBase)
            {
                terrain ??= file.Has(TileSectionId.Terrain) ? TileSections.DecodeTerrain(file.ReadSection(TileSectionId.Terrain)) : null;
                if (terrain != null)
                {
                    file.Put(TileSectionId.Base, TileSections.BaseVersion, baseStamp, TileSections.EncodeBase(BuildBase(terrain, settings, source.metadata.classes)));
                    result.baked.Add(TileSectionId.Base);
                }
            }

            // The segmentation is the slowest input to decode, a tile whose content is current never touches it.
            bool needContent = needHouses || needTrees || needRoads;
            double metresPerPixel = needContent ? source.MetresPerPixel() : 0;
            TifImage segmentation = needContent ? source.segmentation : null;
            int imageWidth = segmentation?.width ?? 0;
            int imageHeight = segmentation?.height ?? 0;

            // Houses, also needed by the trees, which avoid them.
            List<HouseBox> boxes = null;
            if (needHouses || needTrees)
            {
                int minPixels = Math.Max(1, (int)Math.Ceiling(settings.minHouseArea / (metresPerPixel * metresPerPixel)));
                boxes = HouseDetection.FindHouses(segmentation, settings.buildingSegID, minPixels, settings.diagonalAdjacency, out _);
            }
            if (needHouses)
            {
                var random = new System.Random(tileSeed);
                var houses = new BakedHouse[boxes.Count];
                for (int i = 0; i < boxes.Count; i++)
                {
                    HouseBox box = boxes[i];
                    float u = box.center.x / imageWidth;
                    float v = box.center.y / imageHeight;
                    houses[i] = new BakedHouse
                    {
                        u = u,
                        v = v,
                        height = source.heightmap.SampleBilinear(u, v),
                        // Flipping image y turns its clockwise angle into Unity's clockwise-from-above yaw.
                        yaw = box.angle,
                        sizeU = box.size.x / imageWidth,
                        sizeV = box.size.y / imageHeight,
                        seed = unchecked((uint)random.Next()),
                    };
                }
                file.Put(TileSectionId.Houses, TileSections.HousesVersion, houseStamp, TileSections.EncodeHouses(houses));
                result.baked.Add(TileSectionId.Houses);
                result.houseCount = houses.Length;
            }

            if (!allowsTrees)
            {
                if (file.Remove(TileSectionId.Trees))
                    result.removed.Add(TileSectionId.Trees);
            }
            else if (needTrees)
            {
                BakedTrees trees = BakeTrees(source, settings, boxes, tileSeed, metresPerPixel, out string error);
                if (trees == null)
                {
                    result.warnings.Add($"trees: {error}");
                    if (file.Remove(TileSectionId.Trees))
                        result.removed.Add(TileSectionId.Trees);
                }
                else
                {
                    file.Put(TileSectionId.Trees, TileSections.TreesVersion, treeStamp, TileSections.EncodeTrees(trees));
                    result.baked.Add(TileSectionId.Trees);
                    result.treeCount = trees.trees.Length;
                }
            }

            if (needRoads)
            {
                BakedRoads roads = BakeRoads(segmentation, settings, metresPerPixel);
                if (roads == null)
                {
                    result.warnings.Add("roads: extraction failed, see the RoadGen log");
                    if (file.Remove(TileSectionId.Roads))
                        result.removed.Add(TileSectionId.Roads);
                }
                else
                {
                    file.Put(TileSectionId.Roads, TileSections.RoadsVersion, roadStamp, TileSections.EncodeRoads(roads));
                    result.baked.Add(TileSectionId.Roads);
                    result.roadEdgeCount = roads.edges.Length;
                }
            }

            if (result.changed || !File.Exists(result.path))
                file.Save(result.path);
            result.fileBytes = new FileInfo(result.path).Length;
            return result;
        }

        /// <summary>
        /// The base level of <paramref name="terrain"/>: its mips at the base sizes (what the GPU terrain's base pool
        /// would make of it), the height bounds of every quadtree level of the full resolution, and a visual color per
        /// class: the agriculture color, or the segment's color in <paramref name="classes"/> (gray without one).
        /// </summary>
        public static BakedTerrainBase BuildBase(GpuTerrainTileData terrain, TileBakeSettings settings, SatMetadata.ClassInfo[] classes)
        {
            int baseHeightSize = Math.Min(settings.baseHeightResolution, terrain.heightSize);
            int baseClassSize = Math.Min(settings.baseClassResolution, terrain.classSize);
            List<float[]> heightMips = GpuTerrainRenderer.HeightMips(terrain.heights, terrain.heightSize);
            List<byte[]> classMips = GpuTerrainRenderer.ClassMips(terrain.classes, terrain.classSize);
            var data = new BakedTerrainBase
            {
                sourceHeightSize = terrain.sourceHeightSize,
                detailHeightSize = terrain.heightSize,
                detailClassSize = terrain.classSize,
                heightSize = baseHeightSize,
                heights = heightMips.Find(m => m.Length == baseHeightSize * baseHeightSize),
                classSize = baseClassSize,
                classes = classMips.Find(m => m.Length == baseClassSize * baseClassSize),
                palette = new List<GpuTerrainClassKey>(terrain.palette),
                maxDepth = GpuTerrainRenderer.DepthFor(Math.Min(terrain.heightSize, terrain.sourceHeightSize)),
            };
            GpuTerrainRenderer.HeightBounds(terrain.heights, terrain.heightSize, data.maxDepth, out data.minHeights, out data.maxHeights);
            data.heightMin = data.minHeights[0][0];
            data.heightMax = data.maxHeights[0][0];
            foreach (var key in data.palette)
                data.colors.Add(key.agriculture ? key.agricultureColor : SegmentColor(classes, key.segId));
            return data;
        }

        private static Color32 SegmentColor(SatMetadata.ClassInfo[] classes, int segId)
        {
            if (classes != null)
            {
                foreach (var info in classes)
                {
                    if (info != null && info.index == segId && info.color != null && info.color.Length >= 3)
                        return info.color32;
                }
            }
            return new Color32(128, 128, 128, 255);
        }

        private static BakedTrees BakeTrees(TileSource source, TileBakeSettings settings, List<HouseBox> houses, int tileSeed,
            double metresPerPixel, out string error)
        {
            TifImage segmentation = source.segmentation;
            int imageWidth = segmentation.width;
            int imageHeight = segmentation.height;
            bool[] inHouse = HouseDetection.Rasterize(houses, imageWidth, imageHeight);
            // Candidates reach the check only inside the image, the forest test comes first.
            bool Blocked(Vector2 p) => inHouse[(long)(int)p.y * imageWidth + (int)p.x];

            List<Vector2> samples = TreeDistribution.Distribute(segmentation, settings.forestSegID,
                (float)(settings.treeRadius / metresPerPixel), (float)(settings.treeMargin / metresPerPixel),
                settings.treeMaxAttempts, tileSeed, Blocked, out error);
            if (samples == null)
                return null;

            int grid = Math.Max(1, settings.treeCellGrid);
            // Own generator, the distribution's sequence stays what it was before trees had attributes.
            var random = new System.Random(unchecked(tileSeed * 31 + 7));
            var heights = new float[samples.Count];
            var cells = new int[samples.Count];
            var counts = new int[grid * grid + 1];
            var unsorted = new BakedTree[samples.Count];
            float heightMin = float.MaxValue, heightMax = float.MinValue;
            for (int i = 0; i < samples.Count; i++)
            {
                float u = samples[i].x / imageWidth;
                float v = samples[i].y / imageHeight;
                heights[i] = source.heightmap.SampleBilinear(u, v);
                heightMin = Math.Min(heightMin, heights[i]);
                heightMax = Math.Max(heightMax, heights[i]);
                unsorted[i] = new BakedTree
                {
                    u = QuantizeFraction(u),
                    v = QuantizeFraction(v),
                    variant = (byte)random.Next(256),
                    scale = (byte)random.Next(256),
                };
                int cellX = Math.Min((int)(u * grid), grid - 1);
                int cellY = Math.Min((int)(v * grid), grid - 1);
                cells[i] = cellY * grid + cellX;
                counts[cells[i] + 1]++;
            }
            if (samples.Count == 0)
                heightMin = heightMax = 0;
            float range = heightMax - heightMin;

            // Counting sort by cell.
            for (int c = 1; c < counts.Length; c++)
                counts[c] += counts[c - 1];
            var cellStart = (int[])counts.Clone();
            var sorted = new BakedTree[samples.Count];
            for (int i = 0; i < samples.Count; i++)
            {
                BakedTree tree = unsorted[i];
                tree.height = range > 0 ? (ushort)Math.Round((heights[i] - heightMin) / range * 65535) : (ushort)0;
                sorted[counts[cells[i]]++] = tree;
            }
            return new BakedTrees { grid = grid, heightMin = heightMin, heightMax = heightMax, cellStart = cellStart, trees = sorted };
        }

        private static BakedRoads BakeRoads(TifImage segmentation, TileBakeSettings settings, double metresPerPixel)
        {
            RoadGraph graph = RoadGraphExtractor.ExtractPixelGraph(segmentation, settings.roadSegID, (float)(1 / metresPerPixel),
                settings.roadSimplifyEpsilon, settings.roadMinSpurLength, settings.roadJunctionMergeRadius,
                settings.roadSmoothingIterations, settings.roadSmoothingStrength, settings.roadReconnectMinScore,
                settings.roadReconnectMaxDistanceFac, settings.roadMinSubgraphSize);
            if (graph == null)
                return null;

            float width = segmentation.width;
            float height = segmentation.height;
            Vector2 ToFraction(Vector2 pixel) => new Vector2(pixel.x / width, pixel.y / height);

            // Edges link nodes by id, the baked graph by index.
            var nodeIndex = new Dictionary<int, int>(graph.Nodes.Count);
            var nodes = new Vector2[graph.Nodes.Count];
            for (int i = 0; i < graph.Nodes.Count; i++)
            {
                nodeIndex[graph.Nodes[i].Id] = i;
                nodes[i] = ToFraction(graph.Nodes[i].Position);
            }
            var edges = new BakedRoadEdge[graph.Edges.Count];
            var points = new List<Vector2>();
            for (int i = 0; i < graph.Edges.Count; i++)
            {
                RoadEdge edge = graph.Edges[i];
                edges[i] = new BakedRoadEdge
                {
                    nodeA = nodeIndex[edge.NodeA],
                    nodeB = nodeIndex[edge.NodeB],
                    firstPoint = points.Count,
                    pointCount = edge.Points.Count,
                    length = (float)(edge.Length * metresPerPixel),
                };
                foreach (var point in edge.Points)
                    points.Add(ToFraction(point));
            }
            return new BakedRoads { nodes = nodes, edges = edges, points = points.ToArray() };
        }

        /// <summary>A tile fraction in [0, 1] to 16 bits, decoded at the bucket's centre.</summary>
        private static ushort QuantizeFraction(float fraction) => (ushort)Math.Clamp((int)(fraction * 65536), 0, 65535);

        private static ulong Combine(ulong a, ulong b) => new StableHash().Add(a).Add(b).value;

        private static bool SameBounds(double[] a, double[] b)
        {
            for (int i = 0; i < 4; i++)
            {
                // Far below a pixel, only guards against the json round trip of the doubles.
                if (Math.Abs(a[i] - b[i]) > 1e-3)
                    return false;
            }
            return true;
        }
    }
}
