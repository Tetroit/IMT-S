using System;
using System.Collections.Generic;
using System.IO;
using ProceduralGeneration.ImageProcessing;
using UnityEngine;

namespace ProceduralGeneration.Baking
{
    /// <summary>
    /// The low resolution copy of a tile every streamed tile keeps (the GPU terrain's base pool), and the height bounds
    /// the GPU terrain culls and streams with. Kept small, the area index holds one per tile.
    /// </summary>
    public sealed class BakedTerrainBase
    {
        /// <summary>Smaller side of the source height map, the GPU terrain splits no finer than that.</summary>
        public int sourceHeightSize;
        /// <summary>Lowest and highest height of the full resolution terrain, metres.</summary>
        public float heightMin;
        public float heightMax;
        /// <summary>Sides of the full resolution terrain section, what the GPU terrain's detail pool is made for.</summary>
        public int detailHeightSize;
        public int detailClassSize;

        public int heightSize;
        /// <summary>heightSize x heightSize metres, row 0 is north. The full resolution's mip of this size.</summary>
        public float[] heights;
        public int classSize;
        /// <summary>classSize x classSize indices into <see cref="palette"/>, row 0 is north.</summary>
        public byte[] classes;
        /// <summary>The tile's terrain classes, shared with the full resolution terrain section.</summary>
        public List<GpuTerrainClassKey> palette = new List<GpuTerrainClassKey>();
        /// <summary>Visual color per <see cref="palette"/> entry: the segment's color from the metadata, or the agriculture color.</summary>
        public List<Color32> colors = new List<Color32>();

        /// <summary>Deepest quadtree level of the full resolution, see <see cref="GpuTerrainRenderer.DepthFor"/>.</summary>
        public int maxDepth;
        /// <summary>Per depth 2^d x 2^d nodes row by row from the north-west: lowest and highest height in metres.</summary>
        public float[][] minHeights;
        public float[][] maxHeights;
    }

    /// <summary>
    /// A house box. Horizontal values are fractions of the tile (u east, v south from the north-west corner), so they
    /// do not depend on the terrain config origin or scale, the height is ground metres.
    /// </summary>
    public struct BakedHouse
    {
        public float u;
        public float v;
        public float height;
        /// <summary>Radians, Unity yaw (clockwise from above) of the box's long side, from +x.</summary>
        public float yaw;
        /// <summary>Box size along its long side, as a fraction of the tile width.</summary>
        public float sizeU;
        /// <summary>Box size across its long side, as a fraction of the tile height.</summary>
        public float sizeV;
        /// <summary>Per house random value, the runtime derives floors and the building seed from it.</summary>
        public uint seed;
    }

    /// <summary>A tree, quantized: 8 bytes.</summary>
    public struct BakedTree
    {
        /// <summary>Tile fraction * 65536, u east, v south.</summary>
        public ushort u;
        public ushort v;
        /// <summary>Over the tile's <see cref="BakedTrees.heightMin"/> to <see cref="BakedTrees.heightMax"/>.</summary>
        public ushort height;
        /// <summary>Random value, the runtime picks the tree mesh with it.</summary>
        public byte variant;
        /// <summary>Random value, the runtime picks the size in its size range with it (0 smallest, 255 largest).</summary>
        public byte scale;
    }

    /// <summary>
    /// The trees of a tile in <see cref="grid"/> x <see cref="grid"/> cells, row by row from the north-west, so they
    /// can be brought in cell by cell. Trees of cell i are [cellStart[i], cellStart[i + 1]).
    /// </summary>
    public sealed class BakedTrees
    {
        public int grid;
        public float heightMin;
        public float heightMax;
        public int[] cellStart;
        public BakedTree[] trees;

        public float U(in BakedTree tree) => (tree.u + 0.5f) / 65536f;
        public float V(in BakedTree tree) => (tree.v + 0.5f) / 65536f;
        public float Height(in BakedTree tree) => heightMin + tree.height / 65535f * (heightMax - heightMin);
    }

    public struct BakedRoadEdge
    {
        public int nodeA;
        public int nodeB;
        /// <summary>Range of <see cref="BakedRoads.points"/>, starts at node A and ends at node B.</summary>
        public int firstPoint;
        public int pointCount;
        /// <summary>Ground metres.</summary>
        public float length;
    }

    /// <summary>The road graph of a tile, positions are tile fractions (u east, v south).</summary>
    public sealed class BakedRoads
    {
        public Vector2[] nodes;
        public BakedRoadEdge[] edges;
        public Vector2[] points;

        /// <summary>The graph <see cref="RoadNetworkBuilder"/> draws, with positions placed by <paramref name="place"/>.</summary>
        public RoadGraph ToGraph(Func<Vector2, Vector2> place)
        {
            var graph = new RoadGraph();
            for (int i = 0; i < nodes.Length; i++)
                graph.Nodes.Add(new RoadNode { Id = i, Position = place(nodes[i]) });
            for (int i = 0; i < edges.Length; i++)
            {
                BakedRoadEdge baked = edges[i];
                var edge = new RoadEdge { Id = i, NodeA = baked.nodeA, NodeB = baked.nodeB, Length = baked.length };
                for (int p = 0; p < baked.pointCount; p++)
                    edge.Points.Add(place(points[baked.firstPoint + p]));
                graph.Edges.Add(edge);
                graph.Nodes[baked.nodeA].EdgeIds.Add(i);
                if (baked.nodeB != baked.nodeA)
                    graph.Nodes[baked.nodeB].EdgeIds.Add(i);
            }
            return graph;
        }
    }

    /// <summary>
    /// Payload layouts of the <see cref="TileFile"/> sections, little-endian. Bump a section's version when its layout
    /// or the way it is made changes, older sections are rebaked. Plain arrays only, safe off the main thread.
    /// </summary>
    public static class TileSections
    {
        public const ushort TerrainVersion = 1;
        public const ushort BaseVersion = 2;
        public const ushort HousesVersion = 1;
        public const ushort TreesVersion = 1;
        public const ushort RoadsVersion = 1;

        // ==================== TERRAIN ====================

        /// <summary>
        /// <code>
        /// i32 heightSize, i32 sourceHeightSize, heights (see WriteHeights)
        /// i32 classSize, palette (see WritePalette), u8[classSize²] classes
        /// </code>
        /// Heights are quantized to 16 bits over the tile's range, see <see cref="Quantize"/>.
        /// </summary>
        public static byte[] EncodeTerrain(GpuTerrainTileData data)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(data.heightSize);
            writer.Write(data.sourceHeightSize);
            WriteHeights(writer, data.heights, data.heightSize);
            writer.Write(data.classSize);
            WritePalette(writer, data.palette);
            writer.Write(data.classes);
            writer.Flush();
            return stream.ToArray();
        }

        public static GpuTerrainTileData DecodeTerrain(byte[] payload)
        {
            using var reader = new BinaryReader(new MemoryStream(payload));
            var data = new GpuTerrainTileData { heightSize = reader.ReadInt32(), sourceHeightSize = reader.ReadInt32() };
            data.heights = ReadHeights(reader, data.heightSize, out _, out _);
            data.classSize = reader.ReadInt32();
            data.palette = ReadPalette(reader);
            data.classes = ReadExactly(reader, data.classSize * data.classSize);
            return data;
        }

        // ==================== BASE ====================

        /// <summary>
        /// <code>
        /// i32 sourceHeightSize, f32 heightMin, f32 heightMax, i32 detailHeightSize, i32 detailClassSize
        /// i32 heightSize, heights (see WriteHeights)
        /// i32 classSize, u8[classSize²] classes, palette, per palette entry: u8 r, g, b
        /// i32 maxDepth, per depth d: f32[4^d] min, f32[4^d] max
        /// </code>
        /// </summary>
        public static byte[] EncodeBase(BakedTerrainBase data)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(data.sourceHeightSize);
            writer.Write(data.heightMin);
            writer.Write(data.heightMax);
            writer.Write(data.detailHeightSize);
            writer.Write(data.detailClassSize);
            writer.Write(data.heightSize);
            WriteHeights(writer, data.heights, data.heightSize);
            writer.Write(data.classSize);
            writer.Write(data.classes);
            WritePalette(writer, data.palette);
            for (int i = 0; i < data.palette.Count; i++)
            {
                Color32 color = i < data.colors.Count ? data.colors[i] : new Color32(128, 128, 128, 255);
                writer.Write(color.r);
                writer.Write(color.g);
                writer.Write(color.b);
            }
            writer.Write(data.maxDepth);
            for (int depth = 0; depth <= data.maxDepth; depth++)
            {
                foreach (float h in data.minHeights[depth])
                    writer.Write(h);
                foreach (float h in data.maxHeights[depth])
                    writer.Write(h);
            }
            writer.Flush();
            return stream.ToArray();
        }

        public static BakedTerrainBase DecodeBase(byte[] payload)
        {
            using var reader = new BinaryReader(new MemoryStream(payload));
            var data = new BakedTerrainBase
            {
                sourceHeightSize = reader.ReadInt32(),
                heightMin = reader.ReadSingle(),
                heightMax = reader.ReadSingle(),
                detailHeightSize = reader.ReadInt32(),
                detailClassSize = reader.ReadInt32(),
                heightSize = reader.ReadInt32(),
            };
            data.heights = ReadHeights(reader, data.heightSize, out _, out _);
            data.classSize = reader.ReadInt32();
            data.classes = ReadExactly(reader, data.classSize * data.classSize);
            data.palette = ReadPalette(reader);
            data.colors = new List<Color32>(data.palette.Count);
            for (int i = 0; i < data.palette.Count; i++)
                data.colors.Add(new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), 255));
            data.maxDepth = reader.ReadInt32();
            data.minHeights = new float[data.maxDepth + 1][];
            data.maxHeights = new float[data.maxDepth + 1][];
            for (int depth = 0; depth <= data.maxDepth; depth++)
            {
                int count = 1 << (2 * depth);
                data.minHeights[depth] = new float[count];
                data.maxHeights[depth] = new float[count];
                for (int i = 0; i < count; i++)
                    data.minHeights[depth][i] = reader.ReadSingle();
                for (int i = 0; i < count; i++)
                    data.maxHeights[depth][i] = reader.ReadSingle();
            }
            return data;
        }

        // ==================== HOUSES ====================

        /// <summary><code>i32 count, per house: f32 u, v, height, yaw, sizeU, sizeV, u32 seed</code></summary>
        public static byte[] EncodeHouses(IReadOnlyList<BakedHouse> houses)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(houses.Count);
            foreach (var house in houses)
            {
                writer.Write(house.u);
                writer.Write(house.v);
                writer.Write(house.height);
                writer.Write(house.yaw);
                writer.Write(house.sizeU);
                writer.Write(house.sizeV);
                writer.Write(house.seed);
            }
            writer.Flush();
            return stream.ToArray();
        }

        public static BakedHouse[] DecodeHouses(byte[] payload)
        {
            using var reader = new BinaryReader(new MemoryStream(payload));
            var houses = new BakedHouse[reader.ReadInt32()];
            for (int i = 0; i < houses.Length; i++)
            {
                houses[i] = new BakedHouse
                {
                    u = reader.ReadSingle(),
                    v = reader.ReadSingle(),
                    height = reader.ReadSingle(),
                    yaw = reader.ReadSingle(),
                    sizeU = reader.ReadSingle(),
                    sizeV = reader.ReadSingle(),
                    seed = reader.ReadUInt32(),
                };
            }
            return houses;
        }

        // ==================== TREES ====================

        /// <summary>
        /// <code>
        /// i32 grid, f32 heightMin, f32 heightMax, i32 count, i32[grid² + 1] cellStart
        /// per tree: u16 u, u16 v, u16 height, u8 variant, u8 scale
        /// </code>
        /// </summary>
        public static byte[] EncodeTrees(BakedTrees trees)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(trees.grid);
            writer.Write(trees.heightMin);
            writer.Write(trees.heightMax);
            writer.Write(trees.trees.Length);
            foreach (int start in trees.cellStart)
                writer.Write(start);
            foreach (var tree in trees.trees)
            {
                writer.Write(tree.u);
                writer.Write(tree.v);
                writer.Write(tree.height);
                writer.Write(tree.variant);
                writer.Write(tree.scale);
            }
            writer.Flush();
            return stream.ToArray();
        }

        public static BakedTrees DecodeTrees(byte[] payload)
        {
            using var reader = new BinaryReader(new MemoryStream(payload));
            var trees = new BakedTrees
            {
                grid = reader.ReadInt32(),
                heightMin = reader.ReadSingle(),
                heightMax = reader.ReadSingle(),
            };
            int count = reader.ReadInt32();
            trees.cellStart = new int[trees.grid * trees.grid + 1];
            for (int i = 0; i < trees.cellStart.Length; i++)
                trees.cellStart[i] = reader.ReadInt32();
            trees.trees = new BakedTree[count];
            for (int i = 0; i < count; i++)
            {
                trees.trees[i] = new BakedTree
                {
                    u = reader.ReadUInt16(),
                    v = reader.ReadUInt16(),
                    height = reader.ReadUInt16(),
                    variant = reader.ReadByte(),
                    scale = reader.ReadByte(),
                };
            }
            return trees;
        }

        // ==================== ROADS ====================

        /// <summary>
        /// <code>
        /// i32 nodeCount, per node: f32 u, v
        /// i32 edgeCount, per edge: i32 nodeA, nodeB, firstPoint, pointCount, f32 length
        /// i32 pointCount, per point: f32 u, v
        /// </code>
        /// </summary>
        public static byte[] EncodeRoads(BakedRoads roads)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(roads.nodes.Length);
            foreach (var node in roads.nodes)
            {
                writer.Write(node.x);
                writer.Write(node.y);
            }
            writer.Write(roads.edges.Length);
            foreach (var edge in roads.edges)
            {
                writer.Write(edge.nodeA);
                writer.Write(edge.nodeB);
                writer.Write(edge.firstPoint);
                writer.Write(edge.pointCount);
                writer.Write(edge.length);
            }
            writer.Write(roads.points.Length);
            foreach (var point in roads.points)
            {
                writer.Write(point.x);
                writer.Write(point.y);
            }
            writer.Flush();
            return stream.ToArray();
        }

        public static BakedRoads DecodeRoads(byte[] payload)
        {
            using var reader = new BinaryReader(new MemoryStream(payload));
            var roads = new BakedRoads { nodes = new Vector2[reader.ReadInt32()] };
            for (int i = 0; i < roads.nodes.Length; i++)
                roads.nodes[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            roads.edges = new BakedRoadEdge[reader.ReadInt32()];
            for (int i = 0; i < roads.edges.Length; i++)
            {
                roads.edges[i] = new BakedRoadEdge
                {
                    nodeA = reader.ReadInt32(),
                    nodeB = reader.ReadInt32(),
                    firstPoint = reader.ReadInt32(),
                    pointCount = reader.ReadInt32(),
                    length = reader.ReadSingle(),
                };
            }
            roads.points = new Vector2[reader.ReadInt32()];
            for (int i = 0; i < roads.points.Length; i++)
                roads.points[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            return roads;
        }

        // ==================== SHARED ====================

        /// <summary>
        /// Heights to 16 bits over their own range: q = round((h - min) / (max - min) * 65535). The step is
        /// (max - min) / 65535, 3 cm for 2 km of relief. Non finite heights count as 0, like the height sampling.
        /// </summary>
        public static ushort[] Quantize(float[] heights, out float min, out float max)
        {
            min = float.MaxValue;
            max = float.MinValue;
            foreach (float h in heights)
            {
                float finite = float.IsNaN(h) || float.IsInfinity(h) ? 0 : h;
                min = Math.Min(min, finite);
                max = Math.Max(max, finite);
            }
            if (heights.Length == 0)
                min = max = 0;
            float range = max - min;
            var quantized = new ushort[heights.Length];
            if (range <= 0)
                return quantized;
            for (int i = 0; i < heights.Length; i++)
            {
                float h = heights[i];
                float finite = float.IsNaN(h) || float.IsInfinity(h) ? 0 : h;
                quantized[i] = (ushort)Math.Round((finite - min) / range * 65535);
            }
            return quantized;
        }

        public static float Dequantize(ushort q, float min, float max) => min + q / 65535f * (max - min);

        /// <summary>
        /// <code>f32 min, f32 max, u16[size²] deltas</code>
        /// Quantized heights, each row stored as differences to the previous texel (wrapping), which deflate packs far
        /// better than the heights themselves.
        /// </summary>
        private static void WriteHeights(BinaryWriter writer, float[] heights, int size)
        {
            ushort[] quantized = Quantize(heights, out float min, out float max);
            writer.Write(min);
            writer.Write(max);
            for (int y = 0; y < size; y++)
            {
                ushort previous = 0;
                for (int x = 0; x < size; x++)
                {
                    ushort q = quantized[y * size + x];
                    writer.Write(unchecked((ushort)(q - previous)));
                    previous = q;
                }
            }
        }

        private static float[] ReadHeights(BinaryReader reader, int size, out float min, out float max)
        {
            min = reader.ReadSingle();
            max = reader.ReadSingle();
            var heights = new float[size * size];
            for (int y = 0; y < size; y++)
            {
                ushort previous = 0;
                for (int x = 0; x < size; x++)
                {
                    ushort q = unchecked((ushort)(previous + reader.ReadUInt16()));
                    heights[y * size + x] = Dequantize(q, min, max);
                    previous = q;
                }
            }
            return heights;
        }

        /// <summary><code>i32 count, per class: i32 segId, u8 agriculture, u8 r, g, b</code></summary>
        public static void WritePalette(BinaryWriter writer, List<GpuTerrainClassKey> palette)
        {
            writer.Write(palette.Count);
            foreach (var key in palette)
            {
                writer.Write(key.segId);
                writer.Write(key.agriculture);
                writer.Write(key.agricultureColor.r);
                writer.Write(key.agricultureColor.g);
                writer.Write(key.agricultureColor.b);
            }
        }

        public static List<GpuTerrainClassKey> ReadPalette(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            var palette = new List<GpuTerrainClassKey>(count);
            for (int i = 0; i < count; i++)
            {
                int segId = reader.ReadInt32();
                bool agriculture = reader.ReadBoolean();
                var color = new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), 255);
                palette.Add(agriculture ? new GpuTerrainClassKey(segId, color) : new GpuTerrainClassKey(segId));
            }
            return palette;
        }

        private static byte[] ReadExactly(BinaryReader reader, int count)
        {
            byte[] bytes = reader.ReadBytes(count);
            if (bytes.Length != count)
                throw new EndOfStreamException("Section is truncated");
            return bytes;
        }
    }
}
