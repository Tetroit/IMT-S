using System;
using System.Collections.Generic;
using ProceduralGeneration.ImageProcessing;
using UnityEngine;

namespace ProceduralGeneration
{
    /// <summary>
    /// Tree point distribution in segmentation pixel space (x right, y down). Shared by <see cref="TreeGenerator"/> and
    /// the tile bake.
    /// </summary>
    public static class TreeDistribution
    {
        /// <summary>
        /// Poisson disk sampling (Bridson) over <paramref name="forestSegID"/> pixels, points are at least
        /// <paramref name="radius"/> pixels apart. Forest regions are disconnected, so every grid cell without a point is
        /// tried as a new seed.
        /// </summary>
        /// <param name="radius">Minimum distance between two points, in pixels.</param>
        /// <param name="margin">Points closer than this to another segment are rejected, in pixels. 0 disables.</param>
        /// <param name="blocked">Optional, rejects a candidate, e.g. one inside a house.</param>
        /// <returns>Null with <paramref name="error"/> set if the radius is too small for the image.</returns>
        public static List<Vector2> Distribute(TifImage segmentation, int forestSegID, float radius, float margin,
            int maxAttempts, int seed, Func<Vector2, bool> blocked, out string error)
        {
            error = null;
            int imageWidth = segmentation.width;
            int imageHeight = segmentation.height;
            float radiusSqr = radius * radius;

            // Background grid, a cell holds at most one point since its diagonal is the radius.
            float cellSize = radius / Mathf.Sqrt(2);
            int gridWidth = Mathf.CeilToInt(imageWidth / cellSize);
            int gridHeight = Mathf.CeilToInt(imageHeight / cellSize);
            long gridCells = (long)gridWidth * gridHeight;
            if (gridCells > int.MaxValue)
            {
                error = $"radius {radius} px is too small for a {imageWidth}x{imageHeight} image";
                return null;
            }
            // Index into samples, -1 = empty.
            int[] grid = new int[gridCells];
            Array.Fill(grid, -1);

            var samples = new List<Vector2>();
            var active = new List<int>();
            var random = new System.Random(seed);

            bool IsForest(Vector2 p)
            {
                if (p.x < 0 || p.y < 0 || p.x >= imageWidth || p.y >= imageHeight)
                    return false;
                return segmentation.Get((int)p.x, (int)p.y) == forestSegID;
            }

            // Margin check probes 2 rings (margin and margin / 2) of 8 directions instead of a full disk,
            // thin gaps between probes can be missed.
            var marginOffsets = new List<Vector2>();
            if (margin > 0)
            {
                for (int ring = 1; ring <= 2; ring++)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        // Rings are rotated by half a step so their probes don't line up.
                        float angle = (i + (ring - 1) * 0.5f) * Mathf.PI / 4;
                        marginOffsets.Add(new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * (margin * ring / 2));
                    }
                }
            }

            bool IsAwayFromBorder(Vector2 p)
            {
                foreach (var offset in marginOffsets)
                {
                    // Clamped, the image edge is not a segment border.
                    int x = Math.Clamp((int)(p.x + offset.x), 0, imageWidth - 1);
                    int y = Math.Clamp((int)(p.y + offset.y), 0, imageHeight - 1);
                    if (segmentation.Get(x, y) != forestSegID)
                        return false;
                }
                return true;
            }

            bool IsFarEnough(Vector2 p)
            {
                int cellX = (int)(p.x / cellSize);
                int cellY = (int)(p.y / cellSize);
                // Points within the radius are at most 2 cells away.
                int minX = Math.Max(cellX - 2, 0);
                int maxX = Math.Min(cellX + 2, gridWidth - 1);
                int minY = Math.Max(cellY - 2, 0);
                int maxY = Math.Min(cellY + 2, gridHeight - 1);
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        int sample = grid[y * gridWidth + x];
                        if (sample >= 0 && (samples[sample] - p).sqrMagnitude < radiusSqr)
                            return false;
                    }
                }
                return true;
            }

            bool IsValid(Vector2 p) => IsForest(p) && IsFarEnough(p) && IsAwayFromBorder(p) && (blocked == null || !blocked(p));

            void AddSample(Vector2 p)
            {
                int index = samples.Count;
                samples.Add(p);
                active.Add(index);
                grid[(int)(p.y / cellSize) * gridWidth + (int)(p.x / cellSize)] = index;
            }

            // Grows points from the active list until the region around them is filled.
            void Grow()
            {
                while (active.Count > 0)
                {
                    int activeIndex = random.Next(active.Count);
                    Vector2 center = samples[active[activeIndex]];
                    bool found = false;
                    for (int attempt = 0; attempt < maxAttempts; attempt++)
                    {
                        // Uniform in the annulus [r, 2r].
                        float angle = (float)(random.NextDouble() * 2 * Math.PI);
                        float distance = radius * Mathf.Sqrt(1 + 3 * (float)random.NextDouble());
                        Vector2 candidate = center + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * distance;
                        if (IsValid(candidate))
                        {
                            AddSample(candidate);
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        // Swap remove, order of the active list does not matter.
                        active[activeIndex] = active[active.Count - 1];
                        active.RemoveAt(active.Count - 1);
                    }
                }
            }

            // Seed every empty cell, this reaches forest patches not connected to the previous ones.
            for (int cellY = 0; cellY < gridHeight; cellY++)
            {
                for (int cellX = 0; cellX < gridWidth; cellX++)
                {
                    if (grid[cellY * gridWidth + cellX] >= 0)
                        continue;
                    for (int attempt = 0; attempt < maxAttempts; attempt++)
                    {
                        var candidate = new Vector2(
                            (cellX + (float)random.NextDouble()) * cellSize,
                            (cellY + (float)random.NextDouble()) * cellSize);
                        if (IsValid(candidate))
                        {
                            AddSample(candidate);
                            Grow();
                            break;
                        }
                    }
                }
            }
            return samples;
        }
    }
}
