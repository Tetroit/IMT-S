using System;
using UnityEngine;

namespace ProceduralGeneration.Baking
{
    /// <summary>
    /// Places baked tile data in Unity space, relative to the <see cref="TerrainCoordinator"/>. Baked data is stored as
    /// tile fractions (u east, v south from the north-west corner) and ground metres, this is the only place the
    /// terrain config origin and scale come in: Unity = (mercator - origin) * scale, heights = metres * meter scale.
    /// Plain math, safe off the main thread.
    /// </summary>
    public readonly struct TileSpace
    {
        private readonly double _minX;
        private readonly double _maxY;
        private readonly double _width;
        private readonly double _height;
        private readonly DoubleVector2 _origin;
        private readonly double _scale;

        /// <summary>Unity units per ground metre, what heights and building sizes are multiplied with.</summary>
        public readonly float meterScale;

        /// <param name="mercatorBounds">[minX, minY, maxX, maxY] of the tile, from its <see cref="TileFile"/>.</param>
        public TileSpace(double[] mercatorBounds, TerrainConfig config) : this(mercatorBounds, config.origin, config.scale)
        {
        }

        /// <param name="origin">Mercator position of Unity (0, 0), see <see cref="TerrainConfig.origin"/>.</param>
        /// <param name="scale">Unity units per mercator unit, see <see cref="TerrainConfig.scale"/>.</param>
        public TileSpace(double[] mercatorBounds, DoubleVector2 origin, double scale)
        {
            _minX = mercatorBounds[0];
            _maxY = mercatorBounds[3];
            _width = mercatorBounds[2] - mercatorBounds[0];
            _height = mercatorBounds[3] - mercatorBounds[1];
            _origin = origin;
            _scale = scale;
            // Same as TerrainConfig.GetMeterScale.
            meterScale = (float)(scale * WebMercator.MercatorPerMeter(origin.y));
        }

        /// <summary>Unity x and z of a tile fraction.</summary>
        public Vector2 ToUnityXZ(float u, float v) => new Vector2(
            (float)((_minX + u * _width - _origin.x) * _scale),
            (float)((_maxY - v * _height - _origin.y) * _scale));

        public Vector3 ToUnity(float u, float v, float heightMetres)
        {
            Vector2 xz = ToUnityXZ(u, v);
            return new Vector3(xz.x, heightMetres * meterScale, xz.y);
        }

        /// <summary>Unity x and z of the north-west corner.</summary>
        public Vector2 northWest => ToUnityXZ(0, 0);

        /// <summary>Unity size of the tile along x and z.</summary>
        public Vector2 size => new Vector2((float)(_width * _scale), (float)(_height * _scale));

        /// <summary>Unity distance on the ground from <paramref name="x"/>, <paramref name="z"/> to the tile, 0 inside it.</summary>
        public float Distance(float x, float z)
        {
            double minX = (_minX - _origin.x) * _scale;
            double maxX = (_minX + _width - _origin.x) * _scale;
            double maxZ = (_maxY - _origin.y) * _scale;
            double minZ = (_maxY - _height - _origin.y) * _scale;
            double dx = Math.Max(Math.Max(minX - x, 0), x - maxX);
            double dz = Math.Max(Math.Max(minZ - z, 0), z - maxZ);
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        /// <summary>Unity size of a box given as fractions of the tile width and height.</summary>
        public Vector2 SizeToUnity(float sizeU, float sizeV) => new Vector2((float)(sizeU * _width * _scale), (float)(sizeV * _height * _scale));

        /// <summary>The house <see cref="HouseGenerator"/> builds on a baked house box.</summary>
        public HouseGenerator.House ToHouse(in BakedHouse house)
        {
            // Quaternion.Euler(0, yaw, 0) without the engine call.
            float half = house.yaw / 2;
            return new HouseGenerator.House
            {
                center = ToUnity(house.u, house.v, house.height),
                rotation = new Quaternion(0, (float)Math.Sin(half), 0, (float)Math.Cos(half)),
                size = SizeToUnity(house.sizeU, house.sizeV),
            };
        }
    }
}
