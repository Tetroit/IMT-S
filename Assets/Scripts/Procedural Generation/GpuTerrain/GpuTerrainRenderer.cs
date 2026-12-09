using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using IMT.Thermal;
using ProceduralGeneration.Baking;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace ProceduralGeneration
{
    /// <summary>
    /// Draws the baked area of the <see cref="TerrainCoordinator"/> on this object from height maps (CDLOD, Strugar 2009). Every frame, per camera, each tile is walked as a quadtree: nodes
    /// outside the camera frustum are dropped, the rest are split while the camera is closer than <see cref="_lodDistance"/>
    /// times the child's size, down to one grid quad per height texel. The selected nodes are one instanced draw of a
    /// single grid that GpuTerrain.hlsl raises by the height map and morphs between levels, so nothing is stored per level.
    /// Tiles are streamed, so GPU memory does not grow with the number of tiles: every tile keeps its baked base level in
    /// the base pool (from the area index, enough for its coarsest levels), and only the tiles close enough to
    /// <see cref="_focus"/> to be split further get a full resolution slice in the fixed size detail pool, read from their
    /// tile file off the main thread. Pool resolutions are the baked ones. The thermal camera reads every class's
    /// thermal values from <see cref="_thermalMaterial"/>'s property map, in the rectangle <see cref="_segmentationMap"/>
    /// gives the class, repeated over the ground.
    /// Thermal cameras (renderers with the Thermal Terrain Feature) draw it with Thermal/Terrain in the feature's pass,
    /// every other camera, the scene view included, with ProceduralGeneration/GpuTerrainVisual.
    /// Only the coordinator's position moves the terrain, its rotation and scale are ignored.
    /// </summary>
    [ExecuteAlways]
    public class GpuTerrainRenderer : MonoBehaviour
    {
        /// <summary>Quads per grid side, must match TERRAIN_GRID in GpuTerrain.hlsl.</summary>
        public const int GridSize = 32;
        // Where in a level's distance band its vertices start moving onto the parent grid, 0 = the band's start.
        // Neighbouring nodes stay crack free while _lodDistance >= 2√2 / MorphStart (4.04).
        private const float MorphStart = 0.7f;
        private const int MaxClasses = 256;
        // Texture array slice limit of D3D11 and most other APIs.
        private const int MaxSlices = 2048;
        // The base pool grows in steps of this many slices.
        private const int BaseGrowStep = 64;

        [Tooltip("Coordinator whose terrain config places the tiles, the one on this object when empty.")]
        [SerializeField] private TerrainCoordinator _coordinator;
        [Tooltip("Thermal/Terrain, found by name when empty (it must then be in a build's always included shaders).")]
        [SerializeField] private Shader _thermalShader;
        [Tooltip("ProceduralGeneration/GpuTerrainVisual, found by name when empty.")]
        [SerializeField] private Shader _visualShader;

        [Header("Thermal")]
        [Tooltip("The terrain's thermal material: its property map is the spritesheet the segmentation map's rectangles " +
                 "pick from. Its surface group is not used, every class has its own.")]
        [SerializeField] private ThermalMaterial _thermalMaterial;
        [Tooltip("Rectangle of the property map and surface group of every terrain class.")]
        [SerializeField] private SegmentationUVMapping _segmentationMap;

        [Header("Level of detail")]
        [Tooltip("A node is split while the camera is closer than this many child node sizes. Higher keeps fine " +
                 "nodes further out. Below 4.1 neighbouring levels can crack.")]
        [Min(4.1f)]
        [SerializeField] private float _lodDistance = 5f;

        [Header("Earth curvature")]
        [Tooltip("Radius in metres the terrain bends down with around each camera, 0 keeps it flat. Only the height " +
                 "bends, the map's xz stay as they are. The thermal atmosphere's earth is 6371 km.")]
        [Min(0)]
        [SerializeField] private float _earthRadius = (float)ThermalMath.EarthRadius;

        [Header("Streaming")]
        [Tooltip("Full resolution tiles stream in around this, the coordinator's focus when empty.")]
        [SerializeField] private Transform _focus;
        [Tooltip("Tiles that can have their full resolution on the GPU at once (detail pool slices). When more need " +
                 "it, the ones closest to the focus, relative to their size, win.")]
        [Range(1, MaxSlices)]
        [SerializeField] private int _detailSlices = 64;
        [Tooltip("A tile's full resolution is loaded once the focus is within (1 + margin) times the distance where it " +
                 "is first drawn, and unloaded past (1 + 2 margin) times it.")]
        [Range(0.05f, 2f)]
        [SerializeField] private float _loadMargin = 0.25f;
        [Tooltip("Tiles read from disk at once, off the main thread.")]
        [Min(1)]
        [SerializeField] private int _maxLoadsInFlight = 4;
        [Tooltip("Full resolution tiles copied to the GPU per frame at most.")]
        [Min(1)]
        [SerializeField] private int _uploadsPerFrame = 2;

        [Header("Visual")]
        [Tooltip("What cameras without the Thermal Terrain Feature (and the scene view) see of the terrain.")]
        [SerializeField] private VisualView _visualView = VisualView.Lit;

        /// <summary>What ProceduralGeneration/GpuTerrainVisual draws, its _TerrainView.</summary>
        public enum VisualView
        {
            [Tooltip("Class colors lit by the main light, with the normal the thermal camera uses.")]
            Lit = 0,
            [Tooltip("The normal the thermal camera uses: the height map's, bent by the thermal material's normal map. " +
                     "World space, xyz as rgb from -1..1 to 0..1.")]
            Normals = 1,
            [Tooltip("The height map's normal alone, world space as rgb.")]
            HeightNormals = 2,
            [Tooltip("Where each pixel reads the property map and normal map: rg is the UV in the sheet.")]
            PropertyUV = 3,
        }

        // GpuTerrain.hlsl's TerrainNode (88 bytes), TerrainTile (24 bytes) and TerrainClass (56 bytes).
        [StructLayout(LayoutKind.Sequential)]
        private struct NodeData
        {
            public Vector2 origin;
            public Vector2 size;
            public Vector4 uvRect;
            public Vector2 morph;
            public float slice;
            public float heightMip;
            public float pool;
            public float tile;
            // Tile index past each edge and corner, -1 none: NW, N, NE, W / E, SW, S, SE.
            public Vector4 neighbours0;
            public Vector4 neighbours1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TileData
        {
            public Vector2 origin;
            public Vector2 size;
            public float slice;
            public float pool;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClassData
        {
            // xy: UV of the rectangle's bottom-left corner, zw: its UV size.
            public Vector4 propertyRect;
            public float windA;
            public float windB;
            public float backside;
            public float historyRow;
            public float vapourDay;
            public float vapourNight;
            public Vector4 color;
        }

        private const int NodeStride = 22 * sizeof(float);
        private const int TileStride = 6 * sizeof(float);
        private const int ClassStride = 14 * sizeof(float);
        // How far past a tile's edge, in tile fractions, a neighbour is looked for.
        private const double NeighbourProbe = 1e-6;

        private sealed class Tile
        {
            public AreaIndex.Entry entry;
            // In _tiles and the shader's _TerrainTiles.
            public int index;
            // World xz of the north-west corner and the size, without the coordinator's position.
            public Vector2 origin;
            public Vector2 size;
            // Deepest quadtree level with the full resolution, and with the base pool's.
            public int maxDepth;
            public int baseMaxDepth;
            // Per depth, 2^d x 2^d nodes row by row from the north-west: lowest and highest height in metres.
            public float[][] minHeights;
            public float[][] maxHeights;

            public int baseSlice;
            public int detailSlice = -1;

            // The tile file the full resolution streams from.
            public string path;
            // Id of the full resolution load in flight, 0 = none.
            public int request;
            // The tile file could not be read, the tile stays on the base pool until the area is uploaded again.
            public bool failed;
            // Focus distance over the distance where the tile is first split past the base pool, below 1 it is needed.
            public float need = float.MaxValue;

            public bool hasDetail => detailSlice >= 0;
            public bool loading => request != 0;
            public bool streams => maxDepth > baseMaxDepth && !failed;
        }

        /// <summary>A full resolution tile read and mipped off the main thread, waiting for its upload.</summary>
        private sealed class LoadResult
        {
            public Tile tile;
            public int request;
            public int generation;
            public List<float[]> heightMips;
            public List<byte[]> classMips;
            public string error;
        }

        /// <summary>
        /// Height and class texture arrays with one slice per tile, all at one resolution, with full mip chains.
        /// </summary>
        private sealed class SlicePool
        {
            private readonly string _name;
            private readonly bool _growable;
            private readonly Stack<int> _free = new Stack<int>();
            private int _used;

            public Texture2DArray heights;
            public Texture2DArray classes;
            public int heightSize;
            public int classSize;

            public SlicePool(string name, bool growable)
            {
                _name = name;
                _growable = growable;
            }

            public int capacity => heights != null ? heights.depth : 0;
            public int freeCount => _free.Count + capacity - _used;
            public int classMipCount => classes != null ? classes.mipmapCount : 1;
            public bool created => heights != null;

            public void Create(int heightSize, int classSize, int depth)
            {
                Release();
                this.heightSize = heightSize;
                this.classSize = classSize;
                Resize(depth);
            }

            /// <returns>A free slice, -1 when a fixed pool is full or a growable one is at <see cref="MaxSlices"/>.</returns>
            public int Allocate(int capacityHint)
            {
                if (_free.Count > 0)
                    return _free.Pop();
                if (_used >= capacity)
                {
                    if (!_growable || capacity >= MaxSlices)
                        return -1;
                    int depth = Math.Max(Math.Max(_used + 1, capacityHint), capacity * 3 / 2);
                    Resize(Math.Min((depth + BaseGrowStep - 1) / BaseGrowStep * BaseGrowStep, MaxSlices));
                }
                return _used++;
            }

            public void Free(int slice) => _free.Push(slice);

            /// <summary>Uploads a tile's mips from the one of this pool's size down.</summary>
            /// <returns>False if the mips do not reach down to this pool's size.</returns>
            public bool Upload(int slice, List<float[]> heightMips, List<byte[]> classMips)
            {
                int heightFirst = MipOfSize(heightMips, heightSize);
                int classFirst = MipOfSize(classMips, classSize);
                if (heightFirst < 0 || classFirst < 0)
                    return false;
                CopyToSlice(heights, slice, heightSize, GraphicsFormat.R32_SFloat, heightMips, heightFirst);
                CopyToSlice(classes, slice, classSize, GraphicsFormat.R8_UNorm, classMips, classFirst);
                return true;
            }

            public long bytes => ArrayBytes(heights, sizeof(float)) + ArrayBytes(classes, 1);

            public void Release()
            {
                DestroyObject(heights);
                DestroyObject(classes);
                heights = null;
                classes = null;
                _free.Clear();
                _used = 0;
            }

            private void Resize(int depth)
            {
                heights = Grow(heights, heightSize, depth, GraphicsFormat.R32_SFloat, FilterMode.Bilinear, $"GPU Terrain {_name} heights");
                classes = Grow(classes, classSize, depth, GraphicsFormat.R8_UNorm, FilterMode.Point, $"GPU Terrain {_name} classes");
            }

            private static int MipOfSize<T>(List<T[]> mips, int size)
            {
                for (int i = 0; i < mips.Count; i++)
                {
                    if (mips[i].Length == size * size)
                        return i;
                }
                return -1;
            }

            private static long ArrayBytes(Texture2DArray array, int texelBytes)
            {
                if (array == null)
                    return 0;
                long texels = 0;
                for (int mip = 0; mip < array.mipmapCount; mip++)
                {
                    long side = Math.Max(array.width >> mip, 1);
                    texels += side * side;
                }
                return texels * texelBytes * array.depth;
            }
        }

        private sealed class CameraState
        {
            public GraphicsBuffer nodes;
            public int count;
            public readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
        }

        private static readonly int NodesId = Shader.PropertyToID("_TerrainNodes");
        private static readonly int ClassesId = Shader.PropertyToID("_TerrainClasses");
        private static readonly int HeightsId = Shader.PropertyToID("_TerrainHeights");
        private static readonly int ClassMapId = Shader.PropertyToID("_TerrainClassMap");
        private static readonly int BaseHeightsId = Shader.PropertyToID("_TerrainBaseHeights");
        private static readonly int BaseClassMapId = Shader.PropertyToID("_TerrainBaseClassMap");
        private static readonly int ParamsId = Shader.PropertyToID("_TerrainParams");
        private static readonly int BaseParamsId = Shader.PropertyToID("_TerrainBaseParams");
        private static readonly int OffsetId = Shader.PropertyToID("_TerrainOffset");
        private static readonly int PropertyTilingId = Shader.PropertyToID("_TerrainPropertyTiling");
        private static readonly int TilesId = Shader.PropertyToID("_TerrainTiles");
        private static readonly int ViewId = Shader.PropertyToID("_TerrainView");

        private readonly List<Tile> _tiles = new List<Tile>();
        // For the neighbour lookup: the tiles by key, and the zooms the area has, finest first.
        private readonly Dictionary<TileBounds, Tile> _tilesByKey = new Dictionary<TileBounds, Tile>();
        private readonly List<int> _zooms = new List<int>();
        // _TerrainTiles, uploaded again when a tile's slice changes.
        private TileData[] _tileData = Array.Empty<TileData>();
        private GraphicsBuffer _tileBuffer;
        private bool _tilesDirty;
        // The coordinator's area that is uploaded, a new one is uploaded again.
        private AreaIndex _area;
        private readonly SlicePool _base = new SlicePool("base", true);
        private readonly SlicePool _detail = new SlicePool("detail", false);
        private Bounds _bounds;

        private readonly ClassData[] _classData = new ClassData[MaxClasses];
        private GraphicsBuffer _classBuffer;

        private GraphicsBuffer _indices;
        private int _indexCount;
        private Material _thermalTerrainMaterial;
        private Material _visualMaterial;
        private float _heightScale;

        // Streaming. Loads finish on worker threads into _loaded, everything else is main thread only.
        private readonly ConcurrentQueue<LoadResult> _loaded = new ConcurrentQueue<LoadResult>();
        private int _nextRequest = 1;
        // Loads started and not yet taken out of _loaded, cancelled ones included.
        private int _inFlight;
        // Bumped by Release, loads of an older generation are dropped.
        private int _generation;
        private readonly List<Tile> _toAdd = new List<Tile>();
        private readonly List<Tile> _toRemove = new List<Tile>();
        private readonly List<Tile> _residents = new List<Tile>();

        private readonly Dictionary<Camera, CameraState> _cameras = new Dictionary<Camera, CameraState>();
        private readonly List<NodeData> _selected = new List<NodeData>();
        private readonly Plane[] _planes = new Plane[6];
        private readonly List<Camera> _staleCameras = new List<Camera>();

        private TerrainCoordinator coordinator => _coordinator != null ? _coordinator : _coordinator = GetComponent<TerrainCoordinator>();

        public int tileCount => _tiles.Count;

        /// <summary>Tiles whose full resolution is on the GPU.</summary>
        public int detailTileCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles)
                {
                    if (tile.hasDetail)
                        count++;
                }
                return count;
            }
        }

        /// <summary>GPU memory of the height and class arrays, both pools.</summary>
        public long textureBytes => _base.bytes + _detail.bytes;

        private void Reset()
        {
            _coordinator = GetComponent<TerrainCoordinator>();
            _thermalShader = Shader.Find("Thermal/Terrain");
            _visualShader = Shader.Find("ProceduralGeneration/GpuTerrainVisual");
        }

        private void OnEnable()
        {
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            ThermalTerrainFeature.Draw += OnThermalDraw;
#if UNITY_EDITOR
            EditorApplication.update += EditorUpdate;
#endif
            Rebuild();
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            ThermalTerrainFeature.Draw -= OnThermalDraw;
#if UNITY_EDITOR
            EditorApplication.update -= EditorUpdate;
#endif
            Release();
        }

        private void Update()
        {
            if (Application.isPlaying)
                Stream();
        }

#if UNITY_EDITOR
        // Update only runs on scene changes outside play mode, streaming has to follow the focus every editor frame.
        private void EditorUpdate()
        {
            if (!Application.isPlaying && this != null && Stream())
            {
                SceneView.RepaintAll();
                EditorApplication.QueuePlayerLoopUpdate();
            }
        }
#endif

        /// <summary>Uploads the coordinator's area again when it changed (reloaded, rebaked) or the detail budget changed.</summary>
        /// <returns>True if it was uploaded again.</returns>
        private bool SyncArea()
        {
            AreaIndex area = coordinator != null ? coordinator.area : null;
            if (area == _area && (!_detail.created || _detail.capacity == _detailSlices))
                return false;
            Rebuild();
            return true;
        }

        /// <summary>
        /// Drops everything uploaded and uploads the base level of every tile of the coordinator's area. The pools are
        /// made at the baked resolutions, the smallest ones when tiles were baked with different settings.
        /// </summary>
        [ContextMenu("Rebuild")]
        public void Rebuild()
        {
            Release();
            _area = coordinator != null ? coordinator.area : null;
            TerrainConfig config = coordinator != null ? coordinator.terrainConfig : null;
            if (_area == null || config == null)
                return;

            int count = 0;
            int baseHeight = int.MaxValue, baseClass = int.MaxValue, detailHeight = int.MaxValue, detailClass = int.MaxValue;
            bool mixed = false;
            foreach (var entry in _area.tiles)
            {
                if (!entry.Has(AreaIndex.Sections.Base))
                    continue;
                if (count > 0 && (entry.baseHeightSize != baseHeight || entry.baseClassSize != baseClass
                                  || entry.detailHeightSize != detailHeight || entry.detailClassSize != detailClass))
                    mixed = true;
                count++;
                baseHeight = Math.Min(baseHeight, entry.baseHeightSize);
                baseClass = Math.Min(baseClass, entry.baseClassSize);
                detailHeight = Math.Min(detailHeight, entry.detailHeightSize);
                detailClass = Math.Min(detailClass, entry.detailClassSize);
            }
            if (count == 0)
            {
                Logger.Logger.LogWarning($"No tile of the area has a terrain, nothing to draw", "ProcGen", this);
                return;
            }
            if (mixed)
                Logger.Logger.LogWarning($"Tiles were baked with different terrain resolutions, the GPU terrain uses the smallest: " +
                                         $"{baseHeight.ToString()}²/{baseClass.ToString()}² base, {detailHeight.ToString()}²/{detailClass.ToString()}² detail. Rebake the area", "ProcGen", this);
            if (!EnsureResources(baseHeight, baseClass, detailHeight, detailClass, count))
                return;
            _heightScale = config.GetMeterScale();

            string bakedRoot = coordinator.bakedRoot;
            foreach (var entry in _area.tiles)
            {
                if (!entry.Has(AreaIndex.Sections.Base))
                    continue;
                try
                {
                    AddTile(entry, config, bakedRoot);
                }
                catch (Exception e)
                {
                    Logger.Logger.LogError($"Base level of tile {entry.key.zoom}-{entry.key.x}-{entry.key.y} could not be uploaded, it is not drawn: {e.Message}", "ProcGen", this);
                }
            }
            BuildTileTable();
            UpdateBounds();
            Logger.Logger.Log($"GPU terrain has {_tiles.Count.ToString()} tiles, {_area.palette.Count.ToString()} classes, " +
                              $"{Megabytes(_base.bytes)} MB base pool ({_base.capacity.ToString()} slices of {_base.heightSize.ToString()}²/{_base.classSize.ToString()}²), " +
                              $"{Megabytes(_detail.bytes)} MB detail pool ({_detail.capacity.ToString()} slices of {_detail.heightSize.ToString()}²/{_detail.classSize.ToString()}²)",
                "ProcGen", this);
        }

        private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("0.0");

        /// <summary>Uploads the base level of a tile, its full resolution streams in once the focus needs it.</summary>
        private void AddTile(AreaIndex.Entry entry, TerrainConfig config, string bakedRoot)
        {
            BakedTerrainBase terrainBase = entry.ReadBase();
            if (terrainBase.palette.Count != entry.remap.Length)
                throw new InvalidOperationException("its palette does not match the area index, rebuild the index");
            RemapClasses(terrainBase.classes, entry.remap);

            var space = new TileSpace(entry.mercatorBounds, config);
            var tile = new Tile
            {
                entry = entry,
                origin = space.northWest,
                size = space.size,
                path = AreaIndex.TilePath(bakedRoot, entry),
                minHeights = terrainBase.minHeights,
                maxHeights = terrainBase.maxHeights,
            };
            // The bounds only reach the baked depth, the detail pool may be smaller than the bake.
            tile.maxDepth = Math.Min(terrainBase.maxDepth, DepthFor(_detail.heightSize));
            tile.baseMaxDepth = Math.Min(tile.maxDepth, DepthFor(_base.heightSize));

            tile.baseSlice = _base.Allocate(0);
            if (tile.baseSlice < 0)
                throw new InvalidOperationException($"the GPU terrain has more than {MaxSlices.ToString()} tiles");
            if (!_base.Upload(tile.baseSlice, HeightMips(terrainBase.heights, terrainBase.heightSize),
                    ClassMips(terrainBase.classes, terrainBase.classSize)))
            {
                _base.Free(tile.baseSlice);
                throw new InvalidOperationException("its base level is smaller than the base pool");
            }
            tile.index = _tiles.Count;
            _tiles.Add(tile);
            _tilesByKey[entry.key] = tile;
        }

        /// <summary>The neighbour lookup's zooms and the shader's tile table, once the tiles are added.</summary>
        private void BuildTileTable()
        {
            _zooms.Clear();
            foreach (var tile in _tiles)
            {
                if (!_zooms.Contains(tile.entry.key.zoom))
                    _zooms.Add(tile.entry.key.zoom);
            }
            _zooms.Sort((a, b) => b.CompareTo(a));
            _tileData = new TileData[_tiles.Count];
            _tileBuffer?.Release();
            _tileBuffer = _tiles.Count > 0 ? new GraphicsBuffer(GraphicsBuffer.Target.Structured, _tiles.Count, TileStride) : null;
            _tilesDirty = true;
        }

        /// <summary>Uploads _TerrainTiles when a tile changed pool since the last upload.</summary>
        private void UploadTileTable()
        {
            if (!_tilesDirty || _tileBuffer == null)
                return;
            for (int i = 0; i < _tiles.Count; i++)
            {
                Tile tile = _tiles[i];
                _tileData[i] = new TileData
                {
                    origin = tile.origin,
                    size = tile.size,
                    slice = tile.hasDetail ? tile.detailSlice : tile.baseSlice,
                    pool = tile.hasDetail ? 1 : 0,
                };
            }
            _tileBuffer.SetData(_tileData);
            _tilesDirty = false;
        }

        /// <summary>
        /// Index of the tile holding the point at tile fractions <paramref name="u"/> (east), <paramref name="v"/>
        /// (south) of <paramref name="tile"/>, a point past its edge; -1 when the area has none there. Tiles of any
        /// zoom, finest first.
        /// </summary>
        private int FindNeighbour(Tile tile, double u, double v)
        {
            TileBounds key = tile.entry.key;
            foreach (int zoom in _zooms)
            {
                double scale = zoom >= key.zoom ? (double)(1L << (zoom - key.zoom)) : 1.0 / (1L << (key.zoom - zoom));
                var probe = new TileBounds((int)Math.Floor((key.x + u) * scale), (int)Math.Floor((key.y + v) * scale), zoom);
                if (_tilesByKey.TryGetValue(probe, out Tile other) && other != tile)
                    return other.index;
            }
            return -1;
        }

        /// <summary>Deepest quadtree level that still has a height texel per grid quad at <paramref name="texels"/>.</summary>
        internal static int DepthFor(int texels)
        {
            int depth = 0;
            while ((GridSize << (depth + 1)) <= texels)
                depth++;
            return depth;
        }

        private static void RemapClasses(byte[] classes, byte[] remap)
        {
            for (int i = 0; i < classes.Length; i++)
                classes[i] = remap[classes[i]];
        }

        // ==================== STREAMING ====================

        // Own focus, otherwise the coordinator's (which falls back to the main camera).
        private bool TryGetFocus(out Vector3 focus)
        {
            if (_focus != null)
            {
                focus = _focus.position;
                return true;
            }
            if (coordinator != null)
                return coordinator.TryGetFocus(out focus);
            Camera main = Camera.main;
            focus = main != null ? main.transform.position : default;
            return main != null;
        }

        /// <summary>
        /// Focus distance to the tile over the distance where <see cref="SelectNode"/> first splits it past the base
        /// pool: a node at baseMaxDepth splits within <see cref="_lodDistance"/> child sizes, and no node of the tile is
        /// closer than the tile itself. Below 1 the tile needs its full resolution.
        /// </summary>
        private float Need(Tile tile, Vector3 focus)
        {
            float childSize = Mathf.Max(tile.size.x, tile.size.y) / (1 << (tile.baseMaxDepth + 1));
            return Mathf.Sqrt(NodeBounds(tile, 0, 0, 0).SqrDistance(focus)) / (_lodDistance * childSize);
        }

        /// <summary>
        /// One streaming step: uploads finished loads, then loads and unloads full resolution tiles by the diff between
        /// what the focus needs now and what is loaded.
        /// </summary>
        /// <returns>True if what is drawn changed.</returns>
        private bool Stream()
        {
            if (!gameObject.scene.IsValid())
                return false;
            bool rebuilt = SyncArea();
            if (_tiles.Count == 0 || !_detail.created)
                return rebuilt;
            bool hasFocus = TryGetFocus(out Vector3 focus);
            bool changed = UploadLoaded(hasFocus, focus) || rebuilt;
            // Without a focus, what is loaded stays.
            if (!hasFocus)
                return changed;

            GetDiff(focus, _toAdd, _toRemove);
            foreach (var tile in _toRemove)
            {
                // A load in flight is dropped when it finishes.
                tile.request = 0;
                if (tile.hasDetail)
                {
                    _detail.Free(tile.detailSlice);
                    tile.detailSlice = -1;
                    _tilesDirty = true;
                    changed = true;
                }
            }
            StartLoads();
            return changed;
        }

        /// <summary>
        /// The diff between what the focus needs and what is held (not the previous focus), so it cannot drift: tiles
        /// to start loading (closest to needing it first) and tiles to unload.
        /// With hysteresis, a tile is loaded below 1 + <see cref="_loadMargin"/> and kept until 1 + 2 margins, so a
        /// focus moving along the edge does not load and unload it every frame.
        /// Fills <see cref="_residents"/> with the tiles that keep their full resolution, least needed first.
        /// </summary>
        private void GetDiff(Vector3 focus, List<Tile> toAdd, List<Tile> toRemove)
        {
            toAdd.Clear();
            toRemove.Clear();
            _residents.Clear();
            float load = 1 + _loadMargin;
            float unload = 1 + 2 * _loadMargin;
            foreach (var tile in _tiles)
            {
                tile.need = Need(tile, focus);
                bool held = tile.hasDetail || tile.loading;
                if (held && tile.need >= unload)
                    toRemove.Add(tile);
                else if (!held && tile.streams && tile.need < load)
                    toAdd.Add(tile);
                else if (tile.hasDetail)
                    _residents.Add(tile);
            }
            toAdd.Sort((a, b) => a.need.CompareTo(b.need));
            _residents.Sort((a, b) => b.need.CompareTo(a.need));
        }

        /// <summary>
        /// Starts the loads of <see cref="_toAdd"/> that will get a detail slice: a free one, or one of a resident tile
        /// that is needed less.
        /// </summary>
        private void StartLoads()
        {
            int loading = 0;
            foreach (var tile in _tiles)
            {
                if (tile.loading)
                    loading++;
            }
            int free = _detail.freeCount - loading;
            int evictable = 0;
            foreach (var tile in _toAdd)
            {
                if (_inFlight >= _maxLoadsInFlight)
                    break;
                if (free > 0)
                    free--;
                else if (evictable < _residents.Count && _residents[evictable].need > tile.need)
                    evictable++;
                else
                    break;
                StartLoad(tile);
            }
        }

        private void StartLoad(Tile tile)
        {
            var result = new LoadResult { tile = tile, request = _nextRequest++, generation = _generation };
            tile.request = result.request;
            _inFlight++;
            string path = tile.path;
            ulong stamp = tile.entry.stamp;
            byte[] remap = tile.entry.remap;
            Task.Run(() =>
            {
                try
                {
                    GpuTerrainTileData data = null;
                    if (!TileFile.TryRead(path, out var file, out string error))
                        result.error = error ?? $"Tile file {path} is missing";
                    else if (AreaIndex.StampOf(file) != stamp)
                        result.error = $"{path} was rebaked since the area index was built, rebuild the index";
                    else if (!file.Has(TileSectionId.Terrain))
                        result.error = $"{path} has no terrain section";
                    else if ((data = TileSections.DecodeTerrain(file.ReadSection(TileSectionId.Terrain))).palette.Count != remap.Length)
                        result.error = $"{path} does not match the area index, rebuild the index";
                    else
                    {
                        RemapClasses(data.classes, remap);
                        result.heightMips = HeightMips(data.heights, data.heightSize);
                        result.classMips = ClassMips(data.classes, data.classSize);
                    }
                }
                catch (Exception e)
                {
                    result.error = e.Message;
                }
                _loaded.Enqueue(result);
            });
        }

        /// <summary>Uploads up to <see cref="_uploadsPerFrame"/> finished loads that still get a detail slice.</summary>
        /// <returns>True if any was uploaded.</returns>
        private bool UploadLoaded(bool hasFocus, Vector3 focus)
        {
            int uploads = 0;
            while (uploads < _uploadsPerFrame && _loaded.TryDequeue(out var result))
            {
                if (result.generation != _generation)
                    continue;
                _inFlight--;
                Tile tile = result.tile;
                if (tile.request != result.request)
                    continue;
                tile.request = 0;
                if (result.error != null)
                {
                    tile.failed = true;
                    Logger.Logger.LogWarning($"{result.error}, the tile keeps its base resolution", "ProcGen", this);
                    continue;
                }
                if (hasFocus)
                    tile.need = Need(tile, focus);
                if (tile.need >= 1 + 2 * _loadMargin || !TryTakeDetailSlice(tile.need, out int slice))
                    continue;
                if (!_detail.Upload(slice, result.heightMips, result.classMips))
                {
                    // Baked smaller than the detail pool.
                    _detail.Free(slice);
                    tile.failed = true;
                    continue;
                }
                tile.detailSlice = slice;
                _tilesDirty = true;
                uploads++;
            }
            return uploads > 0;
        }

        /// <summary>
        /// A free detail slice, or the slice of the resident tile that is needed least when it is needed less than
        /// <paramref name="need"/>, which drops back to its base resolution.
        /// </summary>
        private bool TryTakeDetailSlice(float need, out int slice)
        {
            slice = _detail.Allocate(0);
            if (slice >= 0)
                return true;
            Tile worst = null;
            foreach (var tile in _tiles)
            {
                if (tile.hasDetail && tile.need > need && (worst == null || tile.need > worst.need))
                    worst = tile;
            }
            if (worst == null)
                return false;
            slice = worst.detailSlice;
            worst.detailSlice = -1;
            _tilesDirty = true;
            return true;
        }

        // ==================== RESOURCES ====================

        /// <summary>Shaders, materials, buffers, and the pools at these sizes (made once, <see cref="Release"/> drops them).</summary>
        /// <returns>False if a shader is missing.</returns>
        private bool EnsureResources(int baseHeight, int baseClass, int detailHeight, int detailClass, int baseSlices)
        {
            if (!EnsureResources())
                return false;
            if (!_base.created)
                _base.Create(baseHeight, baseClass, Math.Max(baseSlices, 1));
            if (!_detail.created)
                _detail.Create(detailHeight, detailClass, _detailSlices);
            return true;
        }

        /// <returns>False if a shader is missing.</returns>
        private bool EnsureResources()
        {
            if (_thermalShader == null)
                _thermalShader = Shader.Find("Thermal/Terrain");
            if (_visualShader == null)
                _visualShader = Shader.Find("ProceduralGeneration/GpuTerrainVisual");
            if (_thermalShader == null || _visualShader == null)
            {
                Logger.Logger.LogError($"Thermal/Terrain or ProceduralGeneration/GpuTerrainVisual shader is missing", "ProcGen", this);
                return false;
            }
            if (_thermalTerrainMaterial == null)
            {
                _thermalTerrainMaterial = new Material(_thermalShader) { name = "GPU Terrain (thermal)", hideFlags = HideFlags.DontSave };
                _thermalTerrainMaterial.EnableKeyword(new LocalKeyword(_thermalShader, "THERMAL_TERRAIN_NODES"));
            }
            if (_visualMaterial == null)
                _visualMaterial = new Material(_visualShader) { name = "GPU Terrain (visual)", hideFlags = HideFlags.DontSave };
            if (_indices == null)
            {
                int[] indices = BuildIndices();
                _indexCount = indices.Length;
                _indices = new GraphicsBuffer(GraphicsBuffer.Target.Index, indices.Length, sizeof(int));
                _indices.SetData(indices);
            }
            _classBuffer ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxClasses, ClassStride);
            return true;
        }

        private void Release()
        {
            foreach (var state in _cameras.Values)
                state.nodes?.Release();
            _cameras.Clear();
            _indices?.Release();
            _indices = null;
            _classBuffer?.Release();
            _classBuffer = null;
            _tileBuffer?.Release();
            _tileBuffer = null;
            _base.Release();
            _detail.Release();
            DestroyObject(_thermalTerrainMaterial);
            DestroyObject(_visualMaterial);
            _thermalTerrainMaterial = null;
            _visualMaterial = null;

            _tiles.Clear();
            _tilesByKey.Clear();
            _zooms.Clear();
            _area = null;

            // Loads still running finish into an older generation and are dropped.
            _generation++;
            _inFlight = 0;
            while (_loaded.TryDequeue(out _))
            {
            }
        }

        private static void DestroyObject(UnityEngine.Object target)
        {
            if (target == null)
                return;
            if (Application.isPlaying)
                Destroy(target);
            else
                DestroyImmediate(target);
        }

        /// <summary>
        /// Indices of the grid GpuTerrain.hlsl decodes from the vertex id: (GridSize + 1)² surface vertices row by row
        /// from the north-west, then one skirt vertex under each edge vertex, clockwise from the north-west corner.
        /// </summary>
        private static int[] BuildIndices()
        {
            const int side = GridSize + 1;
            const int perimeter = 4 * GridSize;
            var indices = new List<int>(GridSize * GridSize * 6 + perimeter * 12);
            for (int z = 0; z < GridSize; z++)
            {
                for (int x = 0; x < GridSize; x++)
                {
                    int a = z * side + x;
                    int b = a + 1;
                    int c = a + side;
                    int d = c + 1;
                    // Clockwise seen from above, grid rows go south.
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(d);
                    indices.Add(a);
                    indices.Add(d);
                    indices.Add(c);
                }
            }
            // Both windings, a skirt is seen from either side of the gap it fills.
            int skirtStart = side * side;
            for (int p = 0; p < perimeter; p++)
            {
                int q = (p + 1) % perimeter;
                int e0 = PerimeterVertex(p);
                int e1 = PerimeterVertex(q);
                int s0 = skirtStart + p;
                int s1 = skirtStart + q;
                indices.AddRange(new[] { e0, e1, s1, e0, s1, s0, e0, s1, e1, e0, s0, s1 });
            }
            return indices.ToArray();
        }

        // Surface vertex of perimeter position p, the order of TerrainGridVertex's skirt.
        private static int PerimeterVertex(int p)
        {
            int edge = p / GridSize;
            int t = p % GridSize;
            (int x, int z) = edge switch
            {
                0 => (t, 0),
                1 => (GridSize, t),
                2 => (GridSize - t, GridSize),
                _ => (0, GridSize - t),
            };
            return z * (GridSize + 1) + x;
        }

        // ==================== UPLOAD ====================

        /// <summary>
        /// A GPU only array of <paramref name="depth"/> slices with every slice of <paramref name="old"/> copied over.
        /// </summary>
        private static Texture2DArray Grow(Texture2DArray old, int size, int depth, GraphicsFormat format, FilterMode filter, string name)
        {
            var array = new Texture2DArray(size, size, depth, format, TextureCreationFlags.MipChain, MipCount(size))
            {
                name = name,
                filterMode = filter,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave,
            };
            // Slices are filled by CopyTexture, the CPU copy would only hold zeros.
            array.Apply(false, true);
            if (old != null)
            {
                for (int i = 0; i < Math.Min(old.depth, depth); i++)
                    Graphics.CopyTexture(old, i, array, i);
                DestroyObject(old);
            }
            return array;
        }

        private static int MipCount(int size)
        {
            int count = 1;
            while ((size >> count) > 0)
                count++;
            return count;
        }

        // Heights average down. Thread safe, the streaming loads run it off the main thread.
        internal static List<float[]> HeightMips(float[] heights, int size)
        {
            var mips = new List<float[]> { heights };
            for (size /= 2; size > 0; size /= 2)
            {
                float[] parent = mips[mips.Count - 1];
                var mip = new float[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int i = 2 * y * 2 * size + 2 * x;
                        mip[y * size + x] = (parent[i] + parent[i + 1] + parent[i + 2 * size] + parent[i + 2 * size + 1]) / 4;
                    }
                }
                mips.Add(mip);
            }
            return mips;
        }

        // Classes keep the most common class of each 2x2 block. Thread safe like HeightMips.
        internal static List<byte[]> ClassMips(byte[] classes, int size)
        {
            var mips = new List<byte[]> { classes };
            for (size /= 2; size > 0; size /= 2)
            {
                byte[] parent = mips[mips.Count - 1];
                var mip = new byte[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int i = 2 * y * 2 * size + 2 * x;
                        mip[y * size + x] = MostCommon(parent[i], parent[i + 1], parent[i + 2 * size], parent[i + 2 * size + 1]);
                    }
                }
                mips.Add(mip);
            }
            return mips;
        }

        private static byte MostCommon(byte a, byte b, byte c, byte d)
        {
            if (a == b || a == c || a == d)
                return a;
            if (b == c || b == d)
                return b;
            return c == d ? c : a;
        }

        // Through a staging texture, so only this slice is uploaded. mips[first] is size x size.
        private static void CopyToSlice<T>(Texture2DArray array, int slice, int size, GraphicsFormat format, List<T[]> mips, int first) where T : struct
        {
            int count = mips.Count - first;
            var staging = new Texture2D(size, size, format, count, TextureCreationFlags.MipChain) { hideFlags = HideFlags.DontSave };
            for (int mip = 0; mip < count; mip++)
                staging.SetPixelData(mips[first + mip], mip);
            staging.Apply(false, true);
            Graphics.CopyTexture(staging, 0, array, slice);
            DestroyObject(staging);
        }

        /// <summary>
        /// Lowest and highest height under every node, with a texel of margin for the bilinear filter, for culling.
        /// </summary>
        private static void BuildHeightBounds(Tile tile, GpuTerrainTileData data) =>
            HeightBounds(data.heights, data.heightSize, tile.maxDepth, out tile.minHeights, out tile.maxHeights);

        /// <summary>
        /// Lowest and highest height under every quadtree node down to <paramref name="maxDepth"/>, per depth 2^d x 2^d
        /// nodes row by row from the north-west, with a texel of margin for the bilinear filter. Thread safe.
        /// </summary>
        internal static void HeightBounds(float[] heights, int size, int maxDepth, out float[][] minHeights, out float[][] maxHeights)
        {
            minHeights = new float[maxDepth + 1][];
            maxHeights = new float[maxDepth + 1][];
            int cells = 1 << maxDepth;
            int texels = size / cells;
            var min = new float[cells * cells];
            var max = new float[cells * cells];
            for (int cz = 0; cz < cells; cz++)
            {
                for (int cx = 0; cx < cells; cx++)
                {
                    float lowest = float.MaxValue, highest = float.MinValue;
                    for (int y = Math.Max(cz * texels - 1, 0); y <= Math.Min((cz + 1) * texels, size - 1); y++)
                    {
                        for (int x = Math.Max(cx * texels - 1, 0); x <= Math.Min((cx + 1) * texels, size - 1); x++)
                        {
                            float h = heights[y * size + x];
                            lowest = Math.Min(lowest, h);
                            highest = Math.Max(highest, h);
                        }
                    }
                    min[cz * cells + cx] = lowest;
                    max[cz * cells + cx] = highest;
                }
            }
            minHeights[maxDepth] = min;
            maxHeights[maxDepth] = max;
            for (int depth = maxDepth - 1; depth >= 0; depth--)
            {
                int parentCells = 1 << depth;
                float[] childMin = minHeights[depth + 1], childMax = maxHeights[depth + 1];
                min = new float[parentCells * parentCells];
                max = new float[parentCells * parentCells];
                for (int z = 0; z < parentCells; z++)
                {
                    for (int x = 0; x < parentCells; x++)
                    {
                        int c = 2 * z * 2 * parentCells + 2 * x;
                        int below = c + 2 * parentCells;
                        min[z * parentCells + x] = Math.Min(Math.Min(childMin[c], childMin[c + 1]), Math.Min(childMin[below], childMin[below + 1]));
                        max[z * parentCells + x] = Math.Max(Math.Max(childMax[c], childMax[c + 1]), Math.Max(childMax[below], childMax[below + 1]));
                    }
                }
                minHeights[depth] = min;
                maxHeights[depth] = max;
            }
        }

        private void UpdateBounds()
        {
            bool first = true;
            foreach (var tile in _tiles)
            {
                Bounds bounds = NodeBounds(tile, 0, 0, 0);
                if (first)
                    _bounds = bounds;
                else
                    _bounds.Encapsulate(bounds);
                first = false;
            }
        }

        // ==================== SELECTION ====================

        // Earth radius in unity units, 0 = flat (also while the terrain is not drawn, so what stands on it stays flat).
        private float curvatureRadius => isActiveAndEnabled ? _earthRadius * _heightScale : 0;

        /// <summary>
        /// How far the terrain under <paramref name="point"/> is drawn below its flat height for a camera at
        /// <paramref name="eye"/>. Trees and houses are lowered by it to stay on the curved terrain.
        /// </summary>
        internal float CurvatureDrop(Vector3 eye, Vector3 point)
        {
            float dx = point.x - eye.x, dz = point.z - eye.z;
            return CurvatureDrop(Mathf.Sqrt(dx * dx + dz * dz));
        }

        /// <summary>
        /// How far the curved terrain falls below the camera's horizontal plane at horizontal distance
        /// <paramref name="distance"/>, as TerrainCurvatureDrop in GpuTerrain.hlsl.
        /// </summary>
        private float CurvatureDrop(float distance)
        {
            float radius = curvatureRadius;
            if (radius <= 0)
                return 0;
            float s = Mathf.Sin(distance / (2 * radius));
            return 2 * radius * s * s;
        }

        /// <summary>
        /// Flat bounds lowered by the curvature drop as seen from <paramref name="eye"/>: the bottom by the drop at
        /// the farthest corner, the top by the drop at the nearest point.
        /// </summary>
        internal Bounds Curved(Bounds bounds, Vector3 eye)
        {
            if (curvatureRadius <= 0)
                return bounds;
            Vector3 min = bounds.min, max = bounds.max;
            float nearX = Mathf.Max(min.x - eye.x, 0, eye.x - max.x);
            float nearZ = Mathf.Max(min.z - eye.z, 0, eye.z - max.z);
            float farX = Mathf.Max(Mathf.Abs(eye.x - min.x), Mathf.Abs(eye.x - max.x));
            float farZ = Mathf.Max(Mathf.Abs(eye.z - min.z), Mathf.Abs(eye.z - max.z));
            min.y -= CurvatureDrop(Mathf.Sqrt(farX * farX + farZ * farZ));
            max.y -= CurvatureDrop(Mathf.Sqrt(nearX * nearX + nearZ * nearZ));
            bounds.SetMinMax(min, max);
            return bounds;
        }

        private Bounds NodeBounds(Tile tile, int depth, int x, int z)
        {
            int cells = 1 << depth;
            Vector2 size = tile.size / cells;
            int cell = z * cells + x;
            // The skirt hangs below the lowest height, as deep as GpuTerrain.hlsl makes it.
            float skirt = 2f * Mathf.Max(size.x, size.y) / GridSize;
            Vector3 offset = transform.position;
            var bounds = new Bounds();
            bounds.SetMinMax(
                offset + new Vector3(tile.origin.x + x * size.x, tile.minHeights[depth][cell] * _heightScale - skirt, tile.origin.y - (z + 1) * size.y),
                offset + new Vector3(tile.origin.x + (x + 1) * size.x, tile.maxHeights[depth][cell] * _heightScale, tile.origin.y - z * size.y));
            return bounds;
        }

        private void SelectNodes(Camera camera)
        {
            _selected.Clear();
            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            Vector3 eye = camera.transform.position;
            foreach (var tile in _tiles)
                SelectNode(tile, 0, 0, 0, eye);
        }

        /// <summary>
        /// CDLOD selection. A node in the frustum is split while the camera is inside its children's range,
        /// otherwise it is drawn, its vertices morphing onto the parent grid over the last part of its own range.
        /// Without its full resolution a tile is split no deeper than the base pool holds.
        /// </summary>
        private void SelectNode(Tile tile, int depth, int x, int z, Vector3 eye)
        {
            // Culled where it is drawn, curved. Levels are picked on the flat distance, as the shader's morph.
            Bounds bounds = NodeBounds(tile, depth, x, z);
            if (!GeometryUtility.TestPlanesAABB(_planes, Curved(bounds, eye)))
                return;

            bool detail = tile.hasDetail;
            int maxDepth = detail ? tile.maxDepth : tile.baseMaxDepth;
            int cells = 1 << depth;
            Vector2 size = tile.size / cells;
            float range = _lodDistance * Mathf.Max(size.x, size.y);
            float childRange = range / 2;
            if (depth < maxDepth && bounds.SqrDistance(eye) < childRange * childRange)
            {
                for (int i = 0; i < 4; i++)
                    SelectNode(tile, depth + 1, 2 * x + (i & 1), 2 * z + (i >> 1), eye);
                return;
            }
            int heightSize = detail ? _detail.heightSize : _base.heightSize;
            var node = new NodeData
            {
                origin = new Vector2(tile.origin.x + x * size.x, tile.origin.y - z * size.y),
                size = size,
                uvRect = new Vector4((float)x / cells, (float)z / cells, 1f / cells, 1f / cells),
                morph = new Vector2(Mathf.Lerp(childRange, range, MorphStart), range),
                slice = detail ? tile.detailSlice : tile.baseSlice,
                heightMip = Mathf.Max(0, Mathf.Log(heightSize / (float)(cells * GridSize), 2)),
                pool = detail ? 1 : 0,
                tile = tile.index,
            };
            SetNeighbours(ref node, tile, cells, x, z);
            _selected.Add(node);
        }

        /// <summary>
        /// The tiles past the node's edges and corners on the tile's border, where GpuTerrain.hlsl's height filter
        /// reaches over the seam; -1 inside the tile, where it never does. Each found at the middle of the node's edge
        /// (or its corner), so a node wider than the tiles past it gets the middle one, the rest of its edge stays
        /// clamped as without neighbours.
        /// </summary>
        private void SetNeighbours(ref NodeData node, Tile tile, int cells, int x, int z)
        {
            node.neighbours0 = new Vector4(-1, -1, -1, -1);
            node.neighbours1 = new Vector4(-1, -1, -1, -1);
            bool west = x == 0, east = x == cells - 1, north = z == 0, south = z == cells - 1;
            if (!west && !east && !north && !south)
                return;
            double middleU = (x + 0.5) / cells, middleV = (z + 0.5) / cells;
            int i = 0;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0)
                        continue;
                    int slot = i++;
                    if ((dx < 0 && !west) || (dx > 0 && !east) || (dz < 0 && !north) || (dz > 0 && !south))
                        continue;
                    double u = dx < 0 ? -NeighbourProbe : dx > 0 ? 1 + NeighbourProbe : middleU;
                    double v = dz < 0 ? -NeighbourProbe : dz > 0 ? 1 + NeighbourProbe : middleV;
                    float neighbour = FindNeighbour(tile, u, v);
                    if (slot < 4)
                        node.neighbours0[slot] = neighbour;
                    else
                        node.neighbours1[slot - 4] = neighbour;
                }
            }
        }

        // ==================== DRAWING ====================

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (camera.cameraType == CameraType.Preview || camera.cameraType == CameraType.Reflection)
                return;
            RemoveStaleCameras();
            if (_tiles.Count == 0 || !EnsureResources())
                return;
            RefreshClasses();
            UploadTileTable();

            if (!_cameras.TryGetValue(camera, out var state))
            {
                state = new CameraState();
                _cameras[camera] = state;
            }
            SelectNodes(camera);
            state.count = _selected.Count;
            if (state.count == 0)
                return;
            if (state.nodes == null || state.nodes.count < state.count)
            {
                state.nodes?.Release();
                state.nodes = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Math.Max(state.count, 64)), NodeStride);
            }
            state.nodes.SetData(_selected);

            MaterialPropertyBlock block = state.block;
            block.Clear();
            // One draw for every tile, so they share the terrain's thermal material (property map).
            if (_thermalMaterial != null)
                _thermalMaterial.ApplyTo(block);
            // Repeats of a class's rectangle per Unity unit on the ground.
            float tileMetres = _segmentationMap != null ? _segmentationMap.tileMetres : 10f;
            block.SetFloat(PropertyTilingId, 1f / Mathf.Max(tileMetres * _heightScale, 1e-6f));
            block.SetBuffer(NodesId, state.nodes);
            block.SetBuffer(ClassesId, _classBuffer);
            block.SetBuffer(TilesId, _tileBuffer);
            block.SetFloat(ViewId, (float)_visualView);
            block.SetTexture(HeightsId, _detail.heights);
            block.SetTexture(ClassMapId, _detail.classes);
            block.SetTexture(BaseHeightsId, _base.heights);
            block.SetTexture(BaseClassMapId, _base.classes);
            block.SetVector(ParamsId, new Vector4(_detail.heightSize, _detail.classSize, _detail.classMipCount, _heightScale));
            block.SetVector(BaseParamsId, new Vector4(_base.heightSize, _base.classSize, _base.classMipCount, 0));
            Vector3 offset = transform.position;
            block.SetVector(OffsetId, new Vector4(offset.x, offset.y, offset.z, curvatureRadius));

            // Thermal cameras draw in the Thermal Terrain Feature's pass (OnThermalDraw), where the RenderObjects
            // override cannot replace the shader.
            if (IsThermal(camera))
                return;
            var renderParams = new RenderParams(_visualMaterial)
            {
                camera = camera,
                layer = gameObject.layer,
                renderingLayerMask = RenderingLayerMask.defaultRenderingLayerMask,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                matProps = block,
                worldBounds = Curved(_bounds, camera.transform.position),
            };
            Graphics.RenderPrimitivesIndexed(renderParams, MeshTopology.Triangles, _indices, _indexCount, 0, state.count);
        }

        private void OnThermalDraw(RasterCommandBuffer cmd, Camera camera)
        {
            if (_thermalTerrainMaterial == null || _indices == null || !_cameras.TryGetValue(camera, out var state) || state.count == 0)
                return;
            cmd.DrawProcedural(_indices, Matrix4x4.identity, _thermalTerrainMaterial, 0, MeshTopology.Triangles,
                _indexCount, state.count, state.block);
        }

        /// <summary>
        /// True when the camera renders with a renderer that has an active Thermal Terrain Feature.
        /// </summary>
        private static bool IsThermal(Camera camera)
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset asset)
                return false;
            ScriptableRenderer renderer = camera.TryGetComponent(out UniversalAdditionalCameraData cameraData)
                ? cameraData.scriptableRenderer
                : asset.scriptableRenderer;
            ReadOnlySpan<ScriptableRendererData> rendererData = asset.rendererDataList;
            for (int i = 0; i < rendererData.Length; i++)
            {
                if (rendererData[i] == null)
                    continue;
                foreach (var feature in rendererData[i].rendererFeatures)
                {
                    if (feature is ThermalTerrainFeature && feature.isActive && asset.GetRenderer(i) == renderer)
                        return true;
                }
            }
            return false;
        }

        public ThermalMaterial thermalMaterial => _thermalMaterial;
        public SegmentationUVMapping segmentationMap => _segmentationMap;

        /// <summary>The area being drawn, null before it is uploaded.</summary>
        public AreaIndex area => _area;

        /// <summary>
        /// Class settings from the <see cref="_segmentationMap"/> every frame, so inspector edits of the rectangles and
        /// groups show at once.
        /// </summary>
        private void RefreshClasses()
        {
            if (_area == null)
                return;
            int count = Math.Min(_area.palette.Count, MaxClasses);
            for (int i = 0; i < count; i++)
            {
                Color32 baked = i < _area.paletteColors.Count ? _area.paletteColors[i] : new Color32(128, 128, 128, 255);
                GpuTerrainClassInfo info = _segmentationMap != null
                    ? _segmentationMap.GetClassInfo(_area.palette[i], baked)
                    : SegmentationUVMapping.DefaultClassInfo(baked);
                Rect rect = info.propertyRect;
                (float windA, float windB) = ThermalSurfaceGroups.Wind(info.surfaceGroup);
                (float vapourDay, float vapourNight) = ThermalSurfaceGroups.Vapour(info.surfaceGroup);
                Color color = info.color.linear;
                _classData[i] = new ClassData
                {
                    // Top-left origin, y down, to the shader's UV: bottom-left origin, v up.
                    propertyRect = new Vector4(rect.x, 1 - rect.y - rect.height, rect.width, rect.height),
                    windA = windA,
                    windB = windB,
                    backside = ThermalSurfaceGroups.Back(info.surfaceGroup),
                    historyRow = ThermalSurfaceGroups.HistoryRow(info.surfaceGroup),
                    vapourDay = vapourDay,
                    vapourNight = vapourNight,
                    color = new Vector4(color.r, color.g, color.b, 1),
                };
            }
            _classBuffer.SetData(_classData);
        }

        /// <summary>Drops cameras that were destroyed.</summary>
        private void RemoveStaleCameras()
        {
            _staleCameras.Clear();
            foreach (var pair in _cameras)
            {
                if (pair.Key == null)
                {
                    pair.Value.nodes?.Release();
                    _staleCameras.Add(pair.Key);
                }
            }
            foreach (var camera in _staleCameras)
                _cameras.Remove(camera);
        }
    }
}
