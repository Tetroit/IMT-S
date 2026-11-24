using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace ProceduralGeneration.Baking
{
    /// <summary>Sections of a <see cref="TileFile"/>, four ASCII characters little-endian.</summary>
    public enum TileSectionId : uint
    {
        /// <summary>Full resolution terrain, see <see cref="TileSections.EncodeTerrain"/>.</summary>
        Terrain = (uint)'T' | ((uint)'E' << 8) | ((uint)'R' << 16) | ((uint)'R' << 24),
        /// <summary>Low resolution terrain and height bounds, copied into the area index.</summary>
        Base = (uint)'B' | ((uint)'A' << 8) | ((uint)'S' << 16) | ((uint)'E' << 24),
        Houses = (uint)'H' | ((uint)'O' << 8) | ((uint)'U' << 16) | ((uint)'S' << 24),
        Trees = (uint)'T' | ((uint)'R' << 8) | ((uint)'E' << 16) | ((uint)'E' << 24),
        Roads = (uint)'R' | ((uint)'O' << 8) | ((uint)'A' << 16) | ((uint)'D' << 24),
    }

    public enum TileCodec : byte
    {
        Raw = 0,
        Deflate = 1,
    }

    /// <summary>
    /// One baked tile: a header with the tile key, its mercator bounds and a table of sections, then the sections,
    /// each stored on its own (compressed, stamped) so it can be read or rebaked without the others.
    /// Plain System.IO only, it is safe off the main thread.
    /// </summary>
    /// <remarks>
    /// Layout, little-endian:
    /// <code>
    /// u32 magic 'IMTT', u16 formatVersion, u16 sectionCount
    /// i32 zoom, i32 x, i32 y
    /// f64 minX, minY, maxX, maxY        mercator bounds of the imagery (EPSG:3857 metres)
    /// sections[]: u32 id, u16 version, u8 codec, u8 reserved, u64 stamp, u64 offset, u32 length, u32 rawLength
    /// section data, each 16 byte aligned
    /// </code>
    /// </remarks>
    public sealed class TileFile
    {
        public const uint Magic = (uint)'I' | ((uint)'M' << 8) | ((uint)'T' << 16) | ((uint)'T' << 24);
        public const ushort FormatVersion = 1;
        private const int Alignment = 16;

        public sealed class Section
        {
            public TileSectionId id;
            /// <summary>Layout version of the section's payload, see <see cref="TileSections"/>.</summary>
            public ushort version;
            public TileCodec codec;
            /// <summary>The inputs and settings the section was baked from.</summary>
            public ulong stamp;
            public long offset;
            public int length;
            public int rawLength;
            // Stored (compressed) bytes, null until loaded or put.
            internal byte[] stored;
        }

        public TileBounds key;
        /// <summary>Mercator bounds [minX, minY, maxX, maxY] of the imagery.</summary>
        public double[] mercatorBounds = new double[4];

        private readonly List<Section> _sections = new List<Section>();
        // The file the header was read from, sections not put since are copied from it on save.
        private string _sourcePath;

        public IReadOnlyList<Section> sections => _sections;

        public TileFile(TileBounds key, double[] mercatorBounds)
        {
            this.key = key;
            this.mercatorBounds = (double[])mercatorBounds.Clone();
        }

        private TileFile() { }

        public bool TryGetSection(TileSectionId id, out Section section)
        {
            foreach (var s in _sections)
            {
                if (s.id == id)
                {
                    section = s;
                    return true;
                }
            }
            section = null;
            return false;
        }

        public bool Has(TileSectionId id) => TryGetSection(id, out _);

        /// <summary>True if the section is there with this payload version and stamp, nothing to rebake.</summary>
        public bool IsCurrent(TileSectionId id, ushort version, ulong stamp) =>
            TryGetSection(id, out var section) && section.version == version && section.stamp == stamp;

        /// <summary>Adds or replaces a section, compressing <paramref name="raw"/> with <paramref name="codec"/>.</summary>
        public void Put(TileSectionId id, ushort version, ulong stamp, byte[] raw, TileCodec codec = TileCodec.Deflate)
        {
            if (!TryGetSection(id, out var section))
            {
                section = new Section { id = id };
                _sections.Add(section);
            }
            section.version = version;
            section.stamp = stamp;
            section.codec = codec;
            section.rawLength = raw.Length;
            section.stored = Encode(raw, codec);
            section.length = section.stored.Length;
        }

        public bool Remove(TileSectionId id) => _sections.RemoveAll(s => s.id == id) > 0;

        /// <summary>Reads the header of the tile file at <paramref name="path"/>, the sections stay on disk.</summary>
        /// <param name="error">Why it failed, null when the file is just missing.</param>
        public static bool TryRead(string path, out TileFile file, out string error)
        {
            file = null;
            error = null;
            if (!File.Exists(path))
                return false;
            try
            {
                using var reader = new BinaryReader(File.OpenRead(path));
                if (reader.ReadUInt32() != Magic)
                {
                    error = $"{path} is not a tile file";
                    return false;
                }
                ushort version = reader.ReadUInt16();
                if (version != FormatVersion)
                {
                    error = $"{path} has format version {version}, expected {FormatVersion}";
                    return false;
                }
                int count = reader.ReadUInt16();
                var loaded = new TileFile { _sourcePath = path };
                int zoom = reader.ReadInt32();
                int x = reader.ReadInt32();
                int y = reader.ReadInt32();
                loaded.key = new TileBounds(x, y, zoom);
                for (int i = 0; i < 4; i++)
                    loaded.mercatorBounds[i] = reader.ReadDouble();
                long fileLength = reader.BaseStream.Length;
                for (int i = 0; i < count; i++)
                {
                    var section = new Section
                    {
                        id = (TileSectionId)reader.ReadUInt32(),
                        version = reader.ReadUInt16(),
                        codec = (TileCodec)reader.ReadByte(),
                    };
                    reader.ReadByte();
                    section.stamp = reader.ReadUInt64();
                    section.offset = reader.ReadInt64();
                    section.length = reader.ReadInt32();
                    section.rawLength = reader.ReadInt32();
                    if (section.offset < 0 || section.length < 0 || section.offset + section.length > fileLength)
                    {
                        error = $"{path} is truncated";
                        return false;
                    }
                    loaded._sections.Add(section);
                }
                file = loaded;
                return true;
            }
            catch (Exception e)
            {
                error = $"Failed to read {path}: {e.Message}";
                return false;
            }
        }

        /// <summary>The decompressed payload of a section, read from disk unless it was put since.</summary>
        /// <returns>Null if the tile has no such section.</returns>
        public byte[] ReadSection(TileSectionId id)
        {
            if (!TryGetSection(id, out var section))
                return null;
            return Decode(LoadStored(section), section.codec, section.rawLength);
        }

        /// <summary>
        /// Writes the tile to <paramref name="path"/>: to a temporary file first, then over the old one, so a reader
        /// never sees half a tile. Sections that were not put are copied from the file the header was read from.
        /// </summary>
        public void Save(string path)
        {
            foreach (var section in _sections)
                LoadStored(section);

            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string temp = path + ".tmp";
            using (var writer = new BinaryWriter(File.Create(temp)))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write((ushort)_sections.Count);
                writer.Write(key.zoom);
                writer.Write(key.x);
                writer.Write(key.y);
                for (int i = 0; i < 4; i++)
                    writer.Write(mercatorBounds[i]);

                const int sectionEntryBytes = 4 + 2 + 1 + 1 + 8 + 8 + 4 + 4;
                long offset = Align(writer.BaseStream.Position + (long)_sections.Count * sectionEntryBytes);
                foreach (var section in _sections)
                {
                    section.offset = offset;
                    section.length = section.stored.Length;
                    writer.Write((uint)section.id);
                    writer.Write(section.version);
                    writer.Write((byte)section.codec);
                    writer.Write((byte)0);
                    writer.Write(section.stamp);
                    writer.Write(section.offset);
                    writer.Write(section.length);
                    writer.Write(section.rawLength);
                    offset = Align(offset + section.length);
                }
                foreach (var section in _sections)
                {
                    while (writer.BaseStream.Position < section.offset)
                        writer.Write((byte)0);
                    writer.Write(section.stored);
                }
            }
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
            _sourcePath = path;
        }

        private static long Align(long position) => (position + Alignment - 1) / Alignment * Alignment;

        private byte[] LoadStored(Section section)
        {
            if (section.stored != null)
                return section.stored;
            if (_sourcePath == null)
                throw new InvalidOperationException($"Section {section.id} has no data");
            using var stream = File.OpenRead(_sourcePath);
            stream.Position = section.offset;
            var stored = new byte[section.length];
            int read = 0;
            while (read < stored.Length)
            {
                int n = stream.Read(stored, read, stored.Length - read);
                if (n <= 0)
                    throw new EndOfStreamException($"{_sourcePath} is truncated");
                read += n;
            }
            section.stored = stored;
            return stored;
        }

        public static byte[] Encode(byte[] raw, TileCodec codec)
        {
            if (codec == TileCodec.Raw)
                return raw;
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, true))
                deflate.Write(raw, 0, raw.Length);
            return output.ToArray();
        }

        public static byte[] Decode(byte[] stored, TileCodec codec, int rawLength)
        {
            if (codec == TileCodec.Raw)
                return stored;
            if (codec != TileCodec.Deflate)
                throw new InvalidDataException($"Unknown codec {codec}");
            var raw = new byte[rawLength];
            using var deflate = new DeflateStream(new MemoryStream(stored), CompressionMode.Decompress);
            int read = 0;
            while (read < rawLength)
            {
                int n = deflate.Read(raw, read, rawLength - read);
                if (n <= 0)
                    throw new InvalidDataException("Section is shorter than its raw length");
                read += n;
            }
            return raw;
        }
    }
}
