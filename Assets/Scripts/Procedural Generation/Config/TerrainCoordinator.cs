using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ProceduralGeneration.Baking;
using UnityEngine;
using UnityEngine.Serialization;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace ProceduralGeneration
{
    /// <summary>
    /// A tile's houses, trees and roads as baked, handed to every <see cref="ITileContentLayer"/> when the tile streams
    /// in. Read and decoded off the main thread, a section the tile does not have is null.
    /// </summary>
    public sealed class TileContent
    {
        public AreaIndex.Entry entry;
        /// <summary>Places the baked tile fractions and metres in the coordinator's space.</summary>
        public TileSpace space;
        public BakedHouse[] houses;
        public BakedTrees trees;
        public BakedRoads roads;

        public TileBounds key => entry.key;
    }

    /// <summary>
    /// A component next to the <see cref="TerrainCoordinator"/> that turns streamed tiles into something drawn. Everything
    /// it builds is in the coordinator's local space and is never saved with the scene.
    /// </summary>
    public interface ITileContentLayer
    {
        /// <summary>The tile streamed in. Main thread, the layer builds what it draws from it.</summary>
        void AddTile(TileContent tile);
        /// <summary>The tile streamed out, the layer frees what it built for it.</summary>
        void RemoveTile(TileBounds key);
        void RemoveAllTiles();
    }

    /// <summary>
    /// Streams the baked area of <see cref="terrainConfig"/> (<see cref="AreaIndex"/> and its tile files in the config's
    /// baked folder) around <see cref="_focus"/>. The index is read once and holds every tile's terrain base level, the
    /// <see cref="GpuTerrainRenderer"/> next to this draws all of them. The houses, trees and roads of the tiles closer
    /// than <see cref="_contentDistance"/> are read from their tile files off the main thread and handed to the
    /// <see cref="ITileContentLayer"/>s on this object, far tiles are released again, so memory does not grow with the
    /// area. Runs every frame, in edit mode too.
    /// </summary>
    [ExecuteAlways]
    public class TerrainCoordinator : MonoBehaviour
    {
        [FormerlySerializedAs("terrainDataConfig")]
        [SerializeField] private TerrainConfig _terrainConfig;

        [Header("Streaming")]
        [Tooltip("Tiles' houses, trees and roads stream around this, and the GPU terrain's full resolution when it has " +
                 "no focus of its own. The main camera when empty.")]
        [SerializeField] private Transform _focus;
        [Tooltip("Houses, trees and roads exist only for tiles whose edge is closer than this to the focus, in Unity " +
                 "units. 0 keeps every tile's content, which runs out of memory with hundreds of tiles.")]
        [Min(0)]
        [SerializeField] private float _contentDistance = 5000;
        [Tooltip("A tile's content is released once the focus is (1 + this) times the content distance away, so a " +
                 "focus moving along the edge does not rebuild it every frame.")]
        [Range(0.05f, 2f)]
        [SerializeField] private float _contentUnloadMargin = 0.25f;
        [Tooltip("Tiles whose content is built per frame at most, building the houses of a dense tile takes a while.")]
        [Min(1)]
        [SerializeField] private int _contentLoadsPerFrame = 1;
        [Tooltip("Tile files read at once, off the main thread.")]
        [Min(1)]
        [SerializeField] private int _maxLoadsInFlight = 4;

        [Header("Gizmos")]
        [Tooltip("Draw the area's tiles in the scene view while this object is selected, the ones with content brighter.")]
        public bool drawTileGizmos = true;

        public TerrainConfig terrainConfig => _terrainConfig;

        private sealed class StreamedTile
        {
            public AreaIndex.Entry entry;
            public TileSpace space;
            public string path;
            // Id of the content load in flight, 0 = none.
            public int request;
            // Handed to the layers, kept so a layer enabled later gets it too.
            public TileContent content;
            // The tile file could not be read, it is not tried again until the area is reloaded.
            public bool failed;
            public float distance;
        }

        private sealed class ContentLoad
        {
            public StreamedTile tile;
            public int request;
            public int generation;
            public TileContent content;
            public string error;
        }

        private AreaIndex _area;
        private bool _areaLoaded;
        private string _areaError;
        private string _bakedRoot;
        // What the tile spaces were made with, the area is reloaded when the config changes.
        private TerrainConfig _areaConfig;
        private DoubleVector2 _areaOrigin;
        private double _areaScale;
        private string _areaFolder;

        private readonly List<StreamedTile> _tiles = new List<StreamedTile>();
        private readonly List<StreamedTile> _toLoad = new List<StreamedTile>();
        private readonly ConcurrentQueue<ContentLoad> _loaded = new ConcurrentQueue<ContentLoad>();
        private readonly List<ITileContentLayer> _layers = new List<ITileContentLayer>();
        private int _nextRequest = 1;
        // Loads started and not yet taken out of _loaded, cancelled ones included.
        private int _inFlight;
        // Bumped whenever everything is dropped, loads of an older generation are discarded.
        private int _generation;

        /// <summary>The baked area, read on first use. Null if there is none, see <see cref="areaError"/>.</summary>
        public AreaIndex area
        {
            get
            {
                if (!_areaLoaded)
                    LoadArea();
                return _area;
            }
        }

        /// <summary>Why <see cref="area"/> is null.</summary>
        public string areaError => _areaError;

        /// <summary>Absolute baked folder of the terrain config, null without one.</summary>
        public string bakedRoot => _terrainConfig != null && !string.IsNullOrWhiteSpace(_terrainConfig.bakedFolder)
            ? Path.GetFullPath(_terrainConfig.bakedFolder)
            : null;

        public int contentTileCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles)
                {
                    if (tile.content != null)
                        count++;
                }
                return count;
            }
        }

        public int loadingTileCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles)
                {
                    if (tile.request != 0)
                        count++;
                }
                return count;
            }
        }

        /// <summary>Where streaming happens around: <see cref="_focus"/>, otherwise the main camera.</summary>
        public bool TryGetFocus(out Vector3 position)
        {
            Transform target = _focus;
            if (target == null)
            {
                Camera main = Camera.main;
                target = main != null ? main.transform : null;
            }
            position = target != null ? target.position : default;
            return target != null;
        }

        private void OnEnable()
        {
#if UNITY_EDITOR
            EditorApplication.update += EditorUpdate;
#endif
        }

        private void OnDisable()
        {
#if UNITY_EDITOR
            EditorApplication.update -= EditorUpdate;
#endif
            UnloadAllContent();
        }

        private void Update()
        {
            if (Application.isPlaying)
                StreamContent();
        }

#if UNITY_EDITOR
        // Update only runs on scene changes outside play mode, streaming has to follow the focus every editor frame.
        private void EditorUpdate()
        {
            if (!Application.isPlaying && this != null && StreamContent())
            {
                SceneView.RepaintAll();
                EditorApplication.QueuePlayerLoopUpdate();
            }
        }
#endif

        // ==================== AREA ====================

        /// <summary>
        /// Drops every tile's content and reads the area index again, after a bake or when the tile files changed.
        /// The <see cref="GpuTerrainRenderer"/> sees the new <see cref="area"/> and uploads it again.
        /// </summary>
        [ContextMenu("Reload Area")]
        public void ReloadArea() => LoadArea();

        private void LoadArea()
        {
            UnloadAllContent();
            _areaLoaded = true;
            _area = null;
            _areaError = null;
            _tiles.Clear();
            _areaConfig = _terrainConfig;
            if (_terrainConfig != null)
            {
                _areaOrigin = _terrainConfig.origin;
                _areaScale = _terrainConfig.scale;
                _areaFolder = _terrainConfig.bakedFolder;
            }

            _bakedRoot = bakedRoot;
            if (_terrainConfig == null)
                _areaError = "No terrain config";
            else if (_bakedRoot == null)
                _areaError = $"Terrain config {_terrainConfig.name} has no baked folder";
            else
            {
                string path = Path.Combine(_bakedRoot, AreaIndex.FileName);
                if (!AreaIndex.TryRead(path, out _area, out string error))
                    _areaError = error ?? $"There is no {path}, bake the area first";
            }

            if (_area != null)
            {
                foreach (var entry in _area.tiles)
                {
                    _tiles.Add(new StreamedTile
                    {
                        entry = entry,
                        space = new TileSpace(entry.mercatorBounds, _terrainConfig),
                        path = AreaIndex.TilePath(_bakedRoot, entry),
                    });
                }
                Logger.Logger.Log($"Area of {_area.tiles.Count.ToString()} tiles, {_area.palette.Count.ToString()} terrain classes from {_bakedRoot}", "ProcGen", this);
            }
            else if (_terrainConfig != null)
            {
                Logger.Logger.LogWarning(_areaError, "ProcGen", this);
            }
        }

        /// <summary>Reloads the area when the terrain config, its origin, scale or baked folder changed.</summary>
        private void SyncArea()
        {
            if (!_areaLoaded)
            {
                LoadArea();
                return;
            }
            bool changed = _areaConfig != _terrainConfig;
            if (!changed && _terrainConfig != null)
            {
                changed = !_terrainConfig.origin.Equals(_areaOrigin) || _terrainConfig.scale != _areaScale
                          || _terrainConfig.bakedFolder != _areaFolder;
            }
            if (changed)
                LoadArea();
        }

        // ==================== CONTENT STREAMING ====================

        /// <summary>
        /// One streaming step: hands finished loads to the layers, releases tiles past the unload distance and starts
        /// loading the nearest tiles inside the load distance.
        /// </summary>
        /// <returns>True if what is drawn changed.</returns>
        private bool StreamContent()
        {
            if (!gameObject.scene.IsValid())
                return false;
            SyncArea();
            if (_area == null)
                return false;
            bool changed = ApplyLoaded();
            if (!TryGetFocus(out Vector3 focus))
                return changed;

            // Tile spaces are relative to the coordinator, only its position moves them (like the GPU terrain).
            Vector3 local = focus - transform.position;
            float unload = _contentDistance * (1 + _contentUnloadMargin);
            _toLoad.Clear();
            foreach (var tile in _tiles)
            {
                tile.distance = tile.space.Distance(local.x, local.z);
                bool held = tile.content != null || tile.request != 0;
                if (held)
                {
                    if (_contentDistance > 0 && tile.distance > unload)
                    {
                        // A load in flight finds the request gone and is dropped.
                        tile.request = 0;
                        if (tile.content != null)
                        {
                            RemoveFromLayers(tile);
                            changed = true;
                        }
                    }
                }
                else if (!tile.failed && HasContent(tile.entry) && (_contentDistance <= 0 || tile.distance < _contentDistance))
                {
                    _toLoad.Add(tile);
                }
            }
            _toLoad.Sort((a, b) => a.distance.CompareTo(b.distance));
            foreach (var tile in _toLoad)
            {
                if (_inFlight >= _maxLoadsInFlight)
                    break;
                StartLoad(tile);
            }
            return changed;
        }

        private static bool HasContent(AreaIndex.Entry entry) =>
            entry.Has(AreaIndex.Sections.Houses) || entry.Has(AreaIndex.Sections.Trees) || entry.Has(AreaIndex.Sections.Roads);

        private void StartLoad(StreamedTile tile)
        {
            var load = new ContentLoad { tile = tile, request = _nextRequest++, generation = _generation };
            tile.request = load.request;
            _inFlight++;
            string path = tile.path;
            var content = new TileContent { entry = tile.entry, space = tile.space };
            Task.Run(() =>
            {
                try
                {
                    if (!TileFile.TryRead(path, out var file, out string error))
                    {
                        load.error = error ?? $"Tile file {path} is missing, rebake the area or rebuild its index";
                    }
                    else
                    {
                        if (file.Has(TileSectionId.Houses))
                            content.houses = TileSections.DecodeHouses(file.ReadSection(TileSectionId.Houses));
                        if (file.Has(TileSectionId.Trees))
                            content.trees = TileSections.DecodeTrees(file.ReadSection(TileSectionId.Trees));
                        if (file.Has(TileSectionId.Roads))
                            content.roads = TileSections.DecodeRoads(file.ReadSection(TileSectionId.Roads));
                        load.content = content;
                    }
                }
                catch (Exception e)
                {
                    load.error = $"Failed to read {path}: {e.Message}";
                }
                _loaded.Enqueue(load);
            });
        }

        /// <summary>Hands up to <see cref="_contentLoadsPerFrame"/> finished loads that are still wanted to the layers.</summary>
        /// <returns>True if any was handed over.</returns>
        private bool ApplyLoaded()
        {
            int applied = 0;
            while (applied < _contentLoadsPerFrame && _loaded.TryDequeue(out var load))
            {
                if (load.generation != _generation)
                    continue;
                _inFlight--;
                StreamedTile tile = load.tile;
                if (tile.request != load.request)
                    continue;
                tile.request = 0;
                if (load.error != null)
                {
                    tile.failed = true;
                    Logger.Logger.LogWarning($"{load.error}, tile {Name(tile.entry.key)} has no houses, trees or roads", "ProcGen", this);
                    continue;
                }
                tile.content = load.content;
                CollectLayers();
                foreach (var layer in _layers)
                    AddToLayer(layer, tile.content);
                applied++;
            }
            return applied > 0;
        }

        private void AddToLayer(ITileContentLayer layer, TileContent content)
        {
            try
            {
                layer.AddTile(content);
            }
            catch (Exception e)
            {
                // One broken layer never stops the others.
                Logger.Logger.LogError($"{layer.GetType().Name} failed on tile {Name(content.key)}: {e}", "ProcGen", this);
            }
        }

        private void RemoveFromLayers(StreamedTile tile)
        {
            CollectLayers();
            foreach (var layer in _layers)
                layer.RemoveTile(tile.entry.key);
            tile.content = null;
        }

        /// <summary>Releases every tile's content, loads in flight are dropped when they finish.</summary>
        private void UnloadAllContent()
        {
            CollectLayers();
            foreach (var layer in _layers)
                layer.RemoveAllTiles();
            foreach (var tile in _tiles)
            {
                tile.content = null;
                tile.request = 0;
            }
            _generation++;
            _inFlight = 0;
            while (_loaded.TryDequeue(out _))
            {
            }
        }

        /// <summary>
        /// Hands every tile that has its content loaded to <paramref name="layer"/>, which has none of them: a layer
        /// calls it when it is enabled, or after it dropped everything to rebuild with new settings.
        /// </summary>
        public void ReplayContent(ITileContentLayer layer)
        {
            foreach (var tile in _tiles)
            {
                if (tile.content != null)
                    AddToLayer(layer, tile.content);
            }
        }

        /// <summary>Rebuilds what <paramref name="layer"/> draws from the loaded tiles, after its settings changed.</summary>
        public void RebuildLayer(ITileContentLayer layer)
        {
            layer.RemoveAllTiles();
            ReplayContent(layer);
        }

        // Enabled layers on this object.
        private void CollectLayers()
        {
            _layers.Clear();
            foreach (var behaviour in GetComponents<MonoBehaviour>())
            {
                if (behaviour is ITileContentLayer layer && behaviour.isActiveAndEnabled)
                    _layers.Add(layer);
            }
        }

        private static string Name(TileBounds key) => $"{key.zoom}-{key.x}-{key.y}";

        private void OnDrawGizmosSelected()
        {
            if (!drawTileGizmos || _terrainConfig == null)
                return;
            var lod = _terrainConfig.lodSettings;
            Vector3 offset = transform.position;
            if (_area == null)
            {
                // Not baked yet, the tiles the config asks for.
                foreach (var tile in _terrainConfig.tiles)
                {
                    DoubleVector2 min = _terrainConfig.MercatorToWorld(tile.min);
                    DoubleVector2 max = _terrainConfig.MercatorToWorld(tile.max);
                    Gizmos.color = TerrainConfig.GetZoomColor(tile.zoom, lod.minZoom, lod.maxZoom);
                    Vector3 center = offset + new Vector3((float)(min.x + max.x) / 2, 0, (float)(min.y + max.y) / 2);
                    Gizmos.DrawWireCube(center, new Vector3((float)(max.x - min.x), 0, (float)(max.y - min.y)));
                }
                return;
            }
            foreach (var tile in _tiles)
            {
                Color color = TerrainConfig.GetZoomColor(tile.entry.key.zoom, lod.minZoom, lod.maxZoom);
                Gizmos.color = tile.content != null ? color : color * 0.5f;
                Vector2 northWest = tile.space.northWest;
                Vector2 size = tile.space.size;
                Vector3 center = offset + new Vector3(northWest.x + size.x / 2, 0, northWest.y - size.y / 2);
                Gizmos.DrawWireCube(center, new Vector3(size.x, 0, size.y));
            }
        }
    }
}
