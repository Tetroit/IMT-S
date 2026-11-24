using System;
using System.IO;
using ProceduralGeneration.ImageProcessing;
using ProceduralGeneration.SatContext;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ProceduralGeneration.Baking
{
    /// <summary>
    /// The downloaded files of one tile, the bake's input: metadata.json, the segmentation, the height map and the
    /// color image. No asset or scene is involved, the folder can be anywhere. Images are loaded on first use.
    /// </summary>
    public sealed class TileSource
    {
        public readonly string folder;
        public readonly SatMetadata metadata;
        public readonly TileBounds key;
        /// <summary>Mercator bounds [minX, minY, maxX, maxY] of the imagery.</summary>
        public readonly double[] mercatorBounds;

        public string metadataPath => Path.Combine(folder, SegmentationApiClient.MetadataFile);
        // The tile API names its files in the metadata, a full job output uses the legacy names.
        public string segmentationPath => ResolvePath(metadata.export?.segmentation?.file, SegmentationApiClient.SegmentationFile, "segmentation_class.tif");
        public string heightPath => ResolvePath(metadata.export?.height?.file, SegmentationApiClient.HeightFile, "height_meters.npy");
        public string colorPath => ResolvePath(metadata.export?.color?.file, SegmentationApiClient.ColorFile, "sat_color.png");

        private TifImage _segmentation;
        private NpyArray _heightmap;
        private Color32[] _colorPixels;
        private int _colorWidth;
        private int _colorHeight;

        private TileSource(string folder, SatMetadata metadata, TileBounds key, double[] mercatorBounds)
        {
            this.folder = folder;
            this.metadata = metadata;
            this.key = key;
            this.mercatorBounds = mercatorBounds;
        }

        /// <summary>Reads metadata.json of the tile in <paramref name="folder"/>, the images stay on disk.</summary>
        public static bool TryOpen(string folder, out TileSource source, out string error)
        {
            source = null;
            error = null;
            string metadataPath = Path.Combine(folder, SegmentationApiClient.MetadataFile);
            if (!File.Exists(metadataPath))
            {
                error = $"{folder} has no {SegmentationApiClient.MetadataFile}";
                return false;
            }
            SatMetadata metadata;
            try
            {
                metadata = SatMetadata.Load(metadataPath);
            }
            catch (Exception e)
            {
                error = $"Failed to read {metadataPath}: {e.Message}";
                return false;
            }
            double[] bounds = metadata?.output?.mercatorBoundsM;
            if (bounds == null || bounds.Length < 4)
            {
                error = $"{metadataPath} has no mercator bounds";
                return false;
            }
            var tile = metadata.export?.tile;
            TileBounds key;
            // Unity serialization leaves an empty tile instead of null, no real tile is zoom 0.
            if (tile != null && tile.z > 0)
                key = new TileBounds(tile.x, tile.y, tile.z);
            else if (!TryParseFolderName(Path.GetFileName(folder.TrimEnd('/', '\\')), out key))
            {
                error = $"{metadataPath} has no tile coordinates and the folder is not named z-x-y";
                return false;
            }
            source = new TileSource(folder, metadata, key, (double[])bounds.Clone());
            return true;
        }

        /// <summary>"z-x-y", like <c>TileDownloadBatch.FolderName</c>.</summary>
        public static bool TryParseFolderName(string name, out TileBounds key)
        {
            key = default;
            string[] parts = name.Split('-');
            if (parts.Length != 3 || !int.TryParse(parts[0], out int z) || !int.TryParse(parts[1], out int x) || !int.TryParse(parts[2], out int y))
                return false;
            key = new TileBounds(x, y, z);
            return true;
        }

        public TifImage segmentation => _segmentation ??= TiffReader.Load(segmentationPath);
        public NpyArray heightmap => _heightmap ??= NpyReader.Load(heightPath);

        public double widthMercator => mercatorBounds[2] - mercatorBounds[0];
        public double heightMercator => mercatorBounds[3] - mercatorBounds[1];

        /// <summary>
        /// Ground metres per segmentation pixel at the tile's centre latitude. Every metre setting of the bake goes
        /// through this, so it means the same on every zoom and does not depend on the terrain config origin.
        /// </summary>
        public double MetresPerPixel()
        {
            double centerY = (mercatorBounds[1] + mercatorBounds[3]) / 2;
            return widthMercator / segmentation.width / WebMercator.MercatorPerMeter(centerY);
        }

        /// <summary>
        /// The agriculture matcher over the color image. Decodes the PNG with a <see cref="Texture2D"/>, so main thread
        /// only. Disabled when there are no colors to match.
        /// </summary>
        public AgricultureMatcher CreateAgricultureMatcher(Color32[] colors)
        {
            if (colors == null || colors.Length == 0)
                return new AgricultureMatcher(colors, null, 0, 0, segmentation.width, segmentation.height);
            if (_colorPixels == null)
            {
                byte[] bytes = File.ReadAllBytes(colorPath);
                var texture = new Texture2D(2, 2, TextureFormat.RGB24, false);
                try
                {
                    if (!texture.LoadImage(bytes))
                        throw new InvalidDataException($"Failed to decode {colorPath}");
                    _colorPixels = texture.GetPixels32();
                    _colorWidth = texture.width;
                    _colorHeight = texture.height;
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            }
            return new AgricultureMatcher(colors, _colorPixels, _colorWidth, _colorHeight, segmentation.width, segmentation.height);
        }

        /// <summary>Stamp of input files: their sizes and modification times, the bake redoes sections whose inputs changed.</summary>
        public ulong InputStamp(params string[] paths)
        {
            var hash = new StableHash();
            foreach (string path in paths)
            {
                var info = new FileInfo(path);
                hash = hash.Add(Path.GetFileName(path)).Add(info.Exists ? info.Length : -1)
                    .Add(info.Exists ? info.LastWriteTimeUtc.Ticks : 0);
            }
            return hash.value;
        }

        /// <summary>The file named by the metadata, otherwise the tile API's file name or the legacy one, whichever exists.</summary>
        private string ResolvePath(string metadataFile, string fileName, string legacyFileName)
        {
            if (!string.IsNullOrEmpty(metadataFile))
                return Path.Combine(folder, metadataFile);
            string path = Path.Combine(folder, fileName);
            string legacyPath = Path.Combine(folder, legacyFileName);
            return File.Exists(path) || !File.Exists(legacyPath) ? path : legacyPath;
        }
    }
}
