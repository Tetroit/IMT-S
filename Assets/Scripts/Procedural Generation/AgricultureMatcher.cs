using System;
using UnityEngine;

namespace ProceduralGeneration
{
    /// <summary>
    /// Picks the agriculture color closest to the average sat color of an image area. Plain arrays only, so the tile
    /// bake can run it without a <see cref="Texture2D"/> or a scene.
    /// </summary>
    public sealed class AgricultureMatcher
    {
        public readonly Color32[] colors;
        private readonly float[] _scores;
        // Color image pixels, rows start at the bottom (Texture2D.GetPixels32 order).
        private readonly Color32[] _pixels;
        private readonly int _width;
        private readonly int _height;
        private readonly double _scaleX;
        private readonly double _scaleY;

        public bool enabled => _pixels != null;

        /// <param name="colors">Agriculture colors to match against.</param>
        /// <param name="pixels">Color image, rows from the bottom, null disables matching.</param>
        /// <param name="width">Color image width.</param>
        /// <param name="height">Color image height.</param>
        /// <param name="imageWidth">Width of the image the areas are given in (the segmentation).</param>
        /// <param name="imageHeight">Height of the image the areas are given in.</param>
        public AgricultureMatcher(Color32[] colors, Color32[] pixels, int width, int height, int imageWidth, int imageHeight)
        {
            this.colors = colors ?? Array.Empty<Color32>();
            _scores = new float[this.colors.Length];
            for (int i = 0; i < this.colors.Length; i++)
                _scores[i] = ColorScore(this.colors[i]);
            if (this.colors.Length == 0 || pixels == null || pixels.Length < width * height || width <= 0 || height <= 0)
                return;
            _pixels = pixels;
            _width = width;
            _height = height;
            _scaleX = (double)_width / imageWidth;
            _scaleY = (double)_height / imageHeight;
        }

        /// <summary>Matcher over a readable texture, disabled when it is missing or not readable.</summary>
        public static AgricultureMatcher FromTexture(Color32[] colors, Texture2D colorImage, int imageWidth, int imageHeight)
        {
            bool readable = colors != null && colors.Length > 0 && colorImage != null && colorImage.isReadable;
            return new AgricultureMatcher(colors,
                readable ? colorImage.GetPixels32() : null,
                readable ? colorImage.width : 0,
                readable ? colorImage.height : 0,
                imageWidth, imageHeight);
        }

        // Agriculture colors are matched by closest score, hue and saturation in [0, 1].
        public static float ColorScore(Color32 color)
        {
            Color.RGBToHSV(color, out float hue, out float saturation, out float brightness);
            return hue + saturation * 0.3f + brightness * 0.2f;
        }

        /// <summary>Average sat color over image pixels [x0, x1) x [y0, y1), returns the closest colors index.</summary>
        public int Closest(int x0, int y0, int x1, int y1)
        {
            // Capped sample grid keeps big quads cheap, total cost stays O(n).
            const int maxSamples = 4;
            int samplesX = Math.Min(maxSamples, x1 - x0);
            int samplesY = Math.Min(maxSamples, y1 - y0);
            long r = 0, g = 0, b = 0;
            for (int sy = 0; sy < samplesY; sy++)
            {
                for (int sx = 0; sx < samplesX; sx++)
                {
                    double px = x0 + (sx + 0.5) * (x1 - x0) / samplesX;
                    double py = y0 + (sy + 0.5) * (y1 - y0) / samplesY;
                    int tx = Math.Clamp((int)(px * _scaleX), 0, _width - 1);
                    // Texture rows start at the bottom, image rows at the top.
                    int ty = _height - 1 - Math.Clamp((int)(py * _scaleY), 0, _height - 1);
                    Color32 c = _pixels[ty * _width + tx];
                    r += c.r;
                    g += c.g;
                    b += c.b;
                }
            }
            int count = samplesX * samplesY;
            var average = new Color32((byte)(r / count), (byte)(g / count), (byte)(b / count), 255);
            float score = ColorScore(average);

            int closest = 0;
            float closestDistance = float.MaxValue;
            for (int i = 0; i < _scores.Length; i++)
            {
                float distance = Math.Abs(_scores[i] - score);
                if (distance < closestDistance)
                {
                    closestDistance = distance;
                    closest = i;
                }
            }
            return closest;
        }
    }
}
