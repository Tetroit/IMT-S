using System;
using System.Collections.Generic;
using ProceduralGeneration.ImageProcessing;
using UnityEngine;

namespace ProceduralGeneration
{
    /// <summary>
    /// Oriented box of one house in segmentation pixel space: x right, y down.
    /// </summary>
    public struct HouseBox
    {
        /// <summary>Box centre in pixels, pixel centres are at .5.</summary>
        public Vector2 center;
        /// <summary>Principal axis angle in radians, from image x towards image y.</summary>
        public float angle;
        /// <summary>Box size in pixels along the principal axis (x) and the perpendicular one (y).</summary>
        public Vector2 size;
        public int pixelCount;
    }

    /// <summary>
    /// Finds houses in a segmentation image, in pixel space. Shared by <see cref="HouseGenerator"/> and the tile bake.
    /// </summary>
    public static class HouseDetection
    {
        /// <summary>
        /// Splits <paramref name="buildingSegID"/> pixels into connected components, discards the ones smaller than
        /// <paramref name="minPixels"/> and fits an oriented bounding box to each remaining one with PCA.
        /// </summary>
        public static List<HouseBox> FindHouses(TifImage segmentation, int buildingSegID, int minPixels, bool diagonalAdjacency, out int discarded)
        {
            int imageWidth = segmentation.width;
            int imageHeight = segmentation.height;
            int[] offsetsX = diagonalAdjacency ? new[] { 1, -1, 0, 0, 1, 1, -1, -1 } : new[] { 1, -1, 0, 0 };
            int[] offsetsY = diagonalAdjacency ? new[] { 0, 0, 1, -1, 1, -1, 1, -1 } : new[] { 0, 0, 1, -1 };

            var houses = new List<HouseBox>();
            bool[] visited = new bool[(long)imageWidth * imageHeight];
            // Pixel indices of the current house, also used as the flood fill queue.
            var pixels = new List<int>();
            discarded = 0;

            for (int start = 0; start < visited.Length; start++)
            {
                if (visited[start] || segmentation.data[start * segmentation.channels] != buildingSegID)
                    continue;

                // Breadth first flood fill, the list grows while it is walked.
                pixels.Clear();
                pixels.Add(start);
                visited[start] = true;
                for (int head = 0; head < pixels.Count; head++)
                {
                    int x = pixels[head] % imageWidth;
                    int y = pixels[head] / imageWidth;
                    for (int i = 0; i < offsetsX.Length; i++)
                    {
                        int nx = x + offsetsX[i];
                        int ny = y + offsetsY[i];
                        if (nx < 0 || ny < 0 || nx >= imageWidth || ny >= imageHeight)
                            continue;
                        int neighbour = ny * imageWidth + nx;
                        if (visited[neighbour] || segmentation.Get(nx, ny) != buildingSegID)
                            continue;
                        visited[neighbour] = true;
                        pixels.Add(neighbour);
                    }
                }

                if (pixels.Count < minPixels)
                {
                    discarded++;
                    continue;
                }

                FitBox(pixels, imageWidth, out Vector2 center, out float angle, out Vector2 size);
                houses.Add(new HouseBox { center = center, angle = angle, size = size, pixelCount = pixels.Count });
            }
            return houses;
        }

        /// <summary>
        /// Marks every pixel whose centre lies inside one of <paramref name="houses"/>, row by row from the top.
        /// </summary>
        public static bool[] Rasterize(List<HouseBox> houses, int imageWidth, int imageHeight)
        {
            var mask = new bool[(long)imageWidth * imageHeight];
            foreach (var house in houses)
            {
                float cos = Mathf.Cos(house.angle);
                float sin = Mathf.Sin(house.angle);
                float halfU = house.size.x / 2;
                float halfV = house.size.y / 2;
                // Axis aligned extent of the rotated box.
                float extentX = Mathf.Abs(cos) * halfU + Mathf.Abs(sin) * halfV;
                float extentY = Mathf.Abs(sin) * halfU + Mathf.Abs(cos) * halfV;
                int minX = Math.Max((int)Mathf.Floor(house.center.x - extentX), 0);
                int maxX = Math.Min((int)Mathf.Ceil(house.center.x + extentX), imageWidth - 1);
                int minY = Math.Max((int)Mathf.Floor(house.center.y - extentY), 0);
                int maxY = Math.Min((int)Mathf.Ceil(house.center.y + extentY), imageHeight - 1);
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        float dx = x + 0.5f - house.center.x;
                        float dy = y + 0.5f - house.center.y;
                        float u = dx * cos + dy * sin;
                        float v = -dx * sin + dy * cos;
                        if (Mathf.Abs(u) <= halfU && Mathf.Abs(v) <= halfV)
                            mask[(long)y * imageWidth + x] = true;
                    }
                }
            }
            return mask;
        }

        /// <summary>
        /// PCA box fit in pixel space. The principal axis is the eigenvector of the pixel covariance with the largest
        /// eigenvalue, the box is the pixel squares' extent along it and its perpendicular.
        /// </summary>
        /// <param name="angle">Principal axis angle in radians, from image x towards image y.</param>
        /// <param name="size">Box size along the principal axis (x) and the perpendicular one (y).</param>
        private static void FitBox(List<int> pixels, int imageWidth, out Vector2 center, out float angle, out Vector2 size)
        {
            // Doubles, the sums of squares lose precision in floats for large houses.
            double meanX = 0, meanY = 0;
            foreach (int pixel in pixels)
            {
                // Pixel centers are at .5.
                meanX += pixel % imageWidth + 0.5;
                meanY += pixel / imageWidth + 0.5;
            }
            meanX /= pixels.Count;
            meanY /= pixels.Count;

            double covXX = 0, covXY = 0, covYY = 0;
            foreach (int pixel in pixels)
            {
                double dx = pixel % imageWidth + 0.5 - meanX;
                double dy = pixel / imageWidth + 0.5 - meanY;
                covXX += dx * dx;
                covXY += dx * dy;
                covYY += dy * dy;
            }

            // Closed form eigenvector angle of the symmetric 2x2 covariance, the 1/n factor cancels out.
            // Isotropic shapes (squares, single pixels) give atan2(0, 0) = 0, an axis aligned box.
            double theta = 0.5 * Math.Atan2(2 * covXY, covXX - covYY);
            double cos = Math.Cos(theta);
            double sin = Math.Sin(theta);

            double minU = double.MaxValue, maxU = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;
            foreach (int pixel in pixels)
            {
                double dx = pixel % imageWidth + 0.5 - meanX;
                double dy = pixel / imageWidth + 0.5 - meanY;
                double u = dx * cos + dy * sin;
                double v = -dx * sin + dy * cos;
                minU = Math.Min(minU, u);
                maxU = Math.Max(maxU, u);
                minV = Math.Min(minV, v);
                maxV = Math.Max(maxV, v);
            }

            // Projected pixel centers miss half a pixel on each side, a unit square projects to |cos| + |sin| on both axes.
            double pad = 0.5 * (Math.Abs(cos) + Math.Abs(sin));
            minU -= pad;
            maxU += pad;
            minV -= pad;
            maxV += pad;

            // Box center is the middle of the extents, not the mean, since shapes are not symmetric.
            double midU = (minU + maxU) / 2;
            double midV = (minV + maxV) / 2;
            center = new Vector2(
                (float)(meanX + midU * cos - midV * sin),
                (float)(meanY + midU * sin + midV * cos));
            angle = (float)theta;
            size = new Vector2((float)(maxU - minU), (float)(maxV - minV));
        }
    }
}
