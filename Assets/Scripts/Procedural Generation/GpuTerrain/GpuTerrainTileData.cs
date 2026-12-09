using System;
using System.Collections.Generic;
using IMT.Thermal;
using UnityEngine;

namespace ProceduralGeneration
{
    /// <summary>
    /// A class of the GPU terrain: a segment, or one agriculture color of the agriculture segment.
    /// </summary>
    public struct GpuTerrainClassKey : IEquatable<GpuTerrainClassKey>
    {
        public int segId;
        public bool agriculture;
        // Matched agriculture color, only meaningful for agriculture classes.
        public Color32 agricultureColor;

        public GpuTerrainClassKey(int segId)
        {
            this.segId = segId;
            agriculture = false;
            agricultureColor = default;
        }

        public GpuTerrainClassKey(int segId, Color32 agricultureColor)
        {
            this.segId = segId;
            agriculture = true;
            this.agricultureColor = agricultureColor;
        }

        public bool Equals(GpuTerrainClassKey other) =>
            segId == other.segId && agriculture == other.agriculture
            && (!agriculture || (agricultureColor.r == other.agricultureColor.r
                                 && agricultureColor.g == other.agricultureColor.g
                                 && agricultureColor.b == other.agricultureColor.b));

        public override bool Equals(object obj) => obj is GpuTerrainClassKey other && Equals(other);

        public override int GetHashCode()
        {
            int color = agriculture ? (agricultureColor.r << 16) | (agricultureColor.g << 8) | agricultureColor.b : -1;
            return (segId * 397) ^ color;
        }
    }

    /// <summary>
    /// What the GPU terrain draws a class with, from its <see cref="SegmentationUVMapping"/>.
    /// </summary>
    public struct GpuTerrainClassInfo
    {
        /// <summary>
        /// Rectangle of the thermal property map (spritesheet) the class reads, 0-1 of the sheet with the origin at its
        /// top-left corner and y down, as <see cref="SegmentationUVMapping"/> takes it.
        /// </summary>
        public Rect propertyRect;
        public ThermalSurfaceGroup surfaceGroup;
        /// <summary>Color of the visual pass.</summary>
        public Color color;
    }

    /// <summary>
    /// One tile's full resolution terrain as the bake stores it (see <see cref="Baking.TileSections.EncodeTerrain"/>):
    /// the height map resampled to a power of 2 square and the terrain class of every pixel, as indices into
    /// <see cref="palette"/>. Heights are metres and the data has no world positions, so it does not depend on the
    /// terrain config origin or scale.
    /// </summary>
    public class GpuTerrainTileData
    {
        public int heightSize;
        /// <summary>heightSize x heightSize metres, row 0 is north.</summary>
        public float[] heights;
        /// <summary>Smaller side of the source height map, finer grids than that would only add vertices.</summary>
        public int sourceHeightSize;
        public int classSize;
        /// <summary>classSize x classSize indices into <see cref="palette"/>, row 0 is north.</summary>
        public byte[] classes;
        public List<GpuTerrainClassKey> palette = new List<GpuTerrainClassKey>();

        /// <summary>
        /// Resamples <paramref name="heightmap"/> to <paramref name="heightSize"/> (bilinear) and the segmentation to
        /// <paramref name="classSize"/> (nearest). Agriculture pixels get the agriculture color matched over their
        /// <paramref name="pixelStep"/> block. Plain data only, the tile bake runs it without a scene.
        /// </summary>
        /// <returns>Null with <paramref name="error"/> set if the tile has more than 256 classes.</returns>
        public static GpuTerrainTileData Build(ImageProcessing.TifImage segmentation, ImageProcessing.NpyArray heightmap,
            int heightSize, int classSize, AgricultureMatcher agriculture, int agricultureSegID, int pixelStep, out string error)
        {
            error = null;
            var data = new GpuTerrainTileData
            {
                heightSize = heightSize,
                heights = new float[heightSize * heightSize],
                sourceHeightSize = Math.Min(heightmap.shape[0], heightmap.shape[1]),
                classSize = classSize,
                classes = new byte[classSize * classSize],
            };
            for (int y = 0; y < heightSize; y++)
                for (int x = 0; x < heightSize; x++)
                    data.heights[y * heightSize + x] = heightmap.SampleBilinear(
                        (x + 0.5f) / heightSize, (y + 0.5f) / heightSize);

            int imageWidth = segmentation.width;
            int imageHeight = segmentation.height;
            int step = Math.Max(pixelStep, 1);
            int blocksX = (imageWidth + step - 1) / step;
            // Matched color index per block, -1 = not matched yet.
            var blockColors = new int[blocksX * ((imageHeight + step - 1) / step)];
            Array.Fill(blockColors, -1);
            bool matchAgriculture = agriculture != null && agriculture.enabled;

            var paletteIndex = new Dictionary<GpuTerrainClassKey, int>();
            for (int y = 0; y < classSize; y++)
            {
                int sy = Math.Min((int)((y + 0.5) * imageHeight / classSize), imageHeight - 1);
                for (int x = 0; x < classSize; x++)
                {
                    int sx = Math.Min((int)((x + 0.5) * imageWidth / classSize), imageWidth - 1);
                    int segId = segmentation.Get(sx, sy);
                    var key = new GpuTerrainClassKey(segId);
                    if (matchAgriculture && segId == agricultureSegID)
                    {
                        int block = sy / step * blocksX + sx / step;
                        if (blockColors[block] < 0)
                        {
                            int x0 = sx / step * step;
                            int y0 = sy / step * step;
                            blockColors[block] = agriculture.Closest(x0, y0,
                                Math.Min(x0 + step, imageWidth), Math.Min(y0 + step, imageHeight));
                        }
                        key = new GpuTerrainClassKey(segId, agriculture.colors[blockColors[block]]);
                    }
                    if (!paletteIndex.TryGetValue(key, out int index))
                    {
                        index = data.palette.Count;
                        if (index > byte.MaxValue)
                        {
                            error = "the tile has more than 256 terrain classes";
                            return null;
                        }
                        paletteIndex[key] = index;
                        data.palette.Add(key);
                    }
                    data.classes[y * classSize + x] = (byte)index;
                }
            }
            return data;
        }
    }
}
