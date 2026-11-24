using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ProceduralGeneration.Baking
{
    /// <summary>
    /// Every baked tile of an area in one file, the only thing the runtime reads up front: per tile its key, bounds,
    /// which sections it has, and its base level (<see cref="BakedTerrainBase"/>, stored as in the tile file). Plus the
    /// area wide terrain class palette, with a remap from each tile's palette to it.
    /// Derived entirely from the tile files, <see cref="Build"/> remakes it without the raw data.
    /// </summary>
    /// <remarks>
    /// Layout, little-endian:
    /// <code>
    /// u32 magic 'IMTA', u16 formatVersion, u16 reserved
    /// palette (see TileSections.WritePalette), the area's terrain classes, then per class: u8 r, g, b visual color
    /// i32 tileCount, tiles sorted by zoom then Morton order of x, y:
    ///   i32 zoom, x, y, f64[4] mercator bounds, u8 section flags, i64 tile file length, u64 tile stamp
    ///   i32 detailHeightSize, detailClassSize, baseHeightSize, baseClassSize (0 without a base section)
    ///   i32 remapCount, u8[remapCount] tile palette -> area palette
    ///   u8 base codec, i32 base rawLength, i32 base length, base bytes (empty without a base section)
    /// </code>
    /// </remarks>
    public sealed class AreaIndex
    {
        public const string FileName = "area.index";
        public const string ManifestFileName = "area.json";
        public const uint Magic = (uint)'I' | ((uint)'M' << 8) | ((uint)'T' << 16) | ((uint)'A' << 24);
        public const ushort FormatVersion = 2;
        /// <summary>The GPU terrain draws at most this many classes.</summary>
        public const int MaxClasses = 256;

        [Flags]
        public enum Sections : byte
        {
            None = 0,
            Terrain = 1,
            Base = 2,
            Houses = 4,
            Trees = 8,
            Roads = 16,
        }

        public sealed class Entry
        {
            public TileBounds key;
            public double[] mercatorBounds = new double[4];
            public Sections sections;
            public long fileLength;
            /// <summary>Hash of the tile's section stamps, a tile file with another one changed since the index was built.</summary>
            public ulong stamp;
            /// <summary>Sides of the tile's full resolution terrain section, 0 without a base section.</summary>
            public int detailHeightSize;
            public int detailClassSize;
            /// <summary>Sides of the tile's base level, 0 without a base section.</summary>
            public int baseHeightSize;
            public int baseClassSize;
            /// <summary>Tile palette index -> <see cref="AreaIndex.palette"/> index.</summary>
            public byte[] remap = Array.Empty<byte>();
            internal TileCodec baseCodec;
            internal int baseRawLength;
            internal byte[] baseStored = Array.Empty<byte>();

            public bool Has(Sections section) => (sections & section) != 0;

            /// <summary>The tile's base level, classes still in the tile palette (see <see cref="remap"/>). Null without one.</summary>
            public BakedTerrainBase ReadBase() => Has(Sections.Base)
                ? TileSections.DecodeBase(TileFile.Decode(baseStored, baseCodec, baseRawLength))
                : null;
        }

        public readonly List<GpuTerrainClassKey> palette = new List<GpuTerrainClassKey>();
        /// <summary>Visual color per <see cref="palette"/> entry.</summary>
        public readonly List<Color32> paletteColors = new List<Color32>();
        public readonly List<Entry> tiles = new List<Entry>();

        /// <summary>Index of the tile with <paramref name="key"/>, binary search.</summary>
        public bool TryFind(TileBounds key, out int index)
        {
            int lo = 0, hi = tiles.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                int order = Compare(tiles[mid].key, key);
                if (order == 0)
                {
                    index = mid;
                    return true;
                }
                if (order < 0)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }
            index = -1;
            return false;
        }

        /// <summary>Indexes every tile file in <paramref name="bakedRoot"/>'s tiles folder.</summary>
        /// <param name="warnings">Tiles that could not be indexed and why.</param>
        public static AreaIndex Build(string bakedRoot, List<string> warnings)
        {
            var index = new AreaIndex();
            var paletteIndex = new Dictionary<GpuTerrainClassKey, int>();
            string folder = Path.Combine(bakedRoot, TileBaker.TilesFolder);
            if (!Directory.Exists(folder))
                return index;
            foreach (string path in Directory.EnumerateFiles(folder, "*" + TileBaker.TileExtension))
            {
                if (!TileFile.TryRead(path, out var file, out string error))
                {
                    warnings.Add(error ?? $"{path} could not be read");
                    continue;
                }
                var entry = new Entry
                {
                    key = file.key,
                    mercatorBounds = (double[])file.mercatorBounds.Clone(),
                    fileLength = new FileInfo(path).Length,
                };
                foreach (var section in file.sections)
                    entry.sections |= Flag(section.id);
                entry.stamp = StampOf(file);

                try
                {
                    if (file.TryGetSection(TileSectionId.Base, out var baseSection))
                    {
                        byte[] payload = file.ReadSection(TileSectionId.Base);
                        BakedTerrainBase terrainBase = TileSections.DecodeBase(payload);
                        entry.detailHeightSize = terrainBase.detailHeightSize;
                        entry.detailClassSize = terrainBase.detailClassSize;
                        entry.baseHeightSize = terrainBase.heightSize;
                        entry.baseClassSize = terrainBase.classSize;
                        entry.remap = new byte[terrainBase.palette.Count];
                        for (int i = 0; i < terrainBase.palette.Count; i++)
                        {
                            GpuTerrainClassKey key = terrainBase.palette[i];
                            if (!paletteIndex.TryGetValue(key, out int global))
                            {
                                global = index.palette.Count;
                                if (global >= MaxClasses)
                                {
                                    warnings.Add($"{path}: the area has more than {MaxClasses} terrain classes, the extra ones draw as class 0");
                                    global = 0;
                                }
                                else
                                {
                                    paletteIndex[key] = global;
                                    index.palette.Add(key);
                                    index.paletteColors.Add(terrainBase.colors[i]);
                                }
                            }
                            entry.remap[i] = (byte)global;
                        }
                        entry.baseCodec = TileCodec.Deflate;
                        entry.baseRawLength = payload.Length;
                        entry.baseStored = TileFile.Encode(payload, entry.baseCodec);
                    }
                }
                catch (Exception e)
                {
                    warnings.Add($"{path}: base section could not be read, {e.Message}");
                    entry.sections &= ~Sections.Base;
                }
                index.tiles.Add(entry);
            }
            index.tiles.Sort((a, b) => Compare(a.key, b.key));
            return index;
        }

        public void Save(string path)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string temp = path + ".tmp";
            using (var writer = new BinaryWriter(File.Create(temp)))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write((ushort)0);
                TileSections.WritePalette(writer, palette);
                for (int i = 0; i < palette.Count; i++)
                {
                    Color32 color = paletteColors[i];
                    writer.Write(color.r);
                    writer.Write(color.g);
                    writer.Write(color.b);
                }
                writer.Write(tiles.Count);
                foreach (var tile in tiles)
                {
                    writer.Write(tile.key.zoom);
                    writer.Write(tile.key.x);
                    writer.Write(tile.key.y);
                    for (int i = 0; i < 4; i++)
                        writer.Write(tile.mercatorBounds[i]);
                    writer.Write((byte)tile.sections);
                    writer.Write(tile.fileLength);
                    writer.Write(tile.stamp);
                    writer.Write(tile.detailHeightSize);
                    writer.Write(tile.detailClassSize);
                    writer.Write(tile.baseHeightSize);
                    writer.Write(tile.baseClassSize);
                    writer.Write(tile.remap.Length);
                    writer.Write(tile.remap);
                    writer.Write((byte)tile.baseCodec);
                    writer.Write(tile.baseRawLength);
                    writer.Write(tile.baseStored.Length);
                    writer.Write(tile.baseStored);
                }
            }
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }

        /// <param name="error">Why it failed, null when the file is just missing.</param>
        public static bool TryRead(string path, out AreaIndex index, out string error)
        {
            index = null;
            error = null;
            if (!File.Exists(path))
                return false;
            try
            {
                using var reader = new BinaryReader(File.OpenRead(path));
                if (reader.ReadUInt32() != Magic)
                {
                    error = $"{path} is not an area index";
                    return false;
                }
                ushort version = reader.ReadUInt16();
                if (version != FormatVersion)
                {
                    error = $"{path} has format version {version}, expected {FormatVersion}";
                    return false;
                }
                reader.ReadUInt16();
                var loaded = new AreaIndex();
                loaded.palette.AddRange(TileSections.ReadPalette(reader));
                for (int i = 0; i < loaded.palette.Count; i++)
                    loaded.paletteColors.Add(new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), 255));
                int count = reader.ReadInt32();
                for (int t = 0; t < count; t++)
                {
                    int zoom = reader.ReadInt32();
                    int x = reader.ReadInt32();
                    int y = reader.ReadInt32();
                    var entry = new Entry { key = new TileBounds(x, y, zoom) };
                    for (int i = 0; i < 4; i++)
                        entry.mercatorBounds[i] = reader.ReadDouble();
                    entry.sections = (Sections)reader.ReadByte();
                    entry.fileLength = reader.ReadInt64();
                    entry.stamp = reader.ReadUInt64();
                    entry.detailHeightSize = reader.ReadInt32();
                    entry.detailClassSize = reader.ReadInt32();
                    entry.baseHeightSize = reader.ReadInt32();
                    entry.baseClassSize = reader.ReadInt32();
                    entry.remap = reader.ReadBytes(reader.ReadInt32());
                    entry.baseCodec = (TileCodec)reader.ReadByte();
                    entry.baseRawLength = reader.ReadInt32();
                    entry.baseStored = reader.ReadBytes(reader.ReadInt32());
                    loaded.tiles.Add(entry);
                }
                index = loaded;
                return true;
            }
            catch (Exception e)
            {
                error = $"Failed to read {path}: {e.Message}";
                return false;
            }
        }

        /// <summary>
        /// Hash of a tile file's section ids, versions and stamps: what <see cref="Entry.stamp"/> holds, so a reader can
        /// tell that the tile file was rebaked since the index was built.
        /// </summary>
        public static ulong StampOf(TileFile file)
        {
            var stamp = new StableHash();
            foreach (var section in file.sections)
                stamp = stamp.Add((uint)section.id).Add(section.version).Add(section.stamp);
            return stamp.value;
        }

        /// <summary>Path of the tile file of <paramref name="entry"/> under <paramref name="bakedRoot"/>.</summary>
        public static string TilePath(string bakedRoot, Entry entry) => TileBaker.TilePath(bakedRoot, entry.key);

        public static Sections Flag(TileSectionId id) => id switch
        {
            TileSectionId.Terrain => Sections.Terrain,
            TileSectionId.Base => Sections.Base,
            TileSectionId.Houses => Sections.Houses,
            TileSectionId.Trees => Sections.Trees,
            TileSectionId.Roads => Sections.Roads,
            _ => Sections.None,
        };

        /// <summary>Zoom first, then Morton order, so tiles close together sit close together in the file.</summary>
        private static int Compare(TileBounds a, TileBounds b)
        {
            if (a.zoom != b.zoom)
                return a.zoom.CompareTo(b.zoom);
            return Morton(a.x, a.y).CompareTo(Morton(b.x, b.y));
        }

        private static ulong Morton(int x, int y) => Spread((uint)x) | (Spread((uint)y) << 1);

        private static ulong Spread(uint v)
        {
            ulong x = v;
            x = (x | (x << 16)) & 0x0000FFFF0000FFFFUL;
            x = (x | (x << 8)) & 0x00FF00FF00FF00FFUL;
            x = (x | (x << 4)) & 0x0F0F0F0F0F0F0F0FUL;
            x = (x | (x << 2)) & 0x3333333333333333UL;
            x = (x | (x << 1)) & 0x5555555555555555UL;
            return x;
        }
    }
}
