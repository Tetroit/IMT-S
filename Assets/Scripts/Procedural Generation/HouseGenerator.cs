using System;
using System.Collections.Generic;
using IMT.Thermal;
using ProceduralGeneration.Baking;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProceduralGeneration
{
    /// <summary>
    /// Draws a procedural building on every baked house of the tiles the <see cref="TerrainCoordinator"/> on this object
    /// streams in. Each tile's buildings are baked into one mesh per square cell and drawn per camera like the trees,
    /// no GameObject per building, and freed again when the tile streams out.
    /// </summary>
    [ExecuteAlways]
    public class HouseGenerator : MonoBehaviour, ITileContentLayer
    {
        [Header("Buildings")]
        [Tooltip("Prefab with a ProceduralBuildingDrawer, its settings, layer and thermal material build and draw every " +
                 "house. Houses are baked into merged meshes, the prefab is never placed in the scene.")]
        [SerializeField] private ProceduralBuildingDrawer _buildingPrefab;
        [Tooltip("Floor count per building including the roof floor, both ends inclusive.")]
        [SerializeField] private Vector2Int _floorRange = new Vector2Int(2, 3);

        [Header("Level Of Detail")]
        [Tooltip("Buildings further from the camera than this are not drawn, in metres.")]
        [Min(0f)]
        [SerializeField] private float _maxDrawDistance = 2000f;
        [Tooltip("Buildings are merged and culled per square cell of this size, in metres.")]
        [Min(1f)]
        [SerializeField] private float _cellSize = 250f;

        [Header("Gizmos")]
        [SerializeField] private Color _gizmoColor = new Color(0.9f, 0.2f, 0.15f);
        [Tooltip("Height of the drawn boxes, in metres.")]
        [Min(0f)]
        [SerializeField] private float _gizmoHeight = 5f;

        /// <summary>
        /// Oriented bounding box of one house, in the coordinator's space. The box sits on <see cref="center"/>.y.
        /// </summary>
        public struct House
        {
            public Vector3 center;
            // Rotation around Y, local x is the principal (longest) axis.
            public Quaternion rotation;
            // Local x and z extents, full size not half.
            public Vector2 size;
        }

        private class BuildingCell
        {
            // Coordinator space, every house of the cell in one mesh.
            public Mesh mesh;
            // Submesh i is drawn with materials[i].
            public Material[] materials;
            public Bounds worldBounds;
        }

        private class TileBuildings
        {
            public House[] houses;
            public readonly List<BuildingCell> cells = new List<BuildingCell>();
            public int buildingCount;
        }

        // Nothing is serialized, the tiles stream in again after a domain reload or scene load.
        private readonly Dictionary<TileBounds, TileBuildings> _tiles = new Dictionary<TileBounds, TileBuildings>();
        private Matrix4x4 _cellsLocalToWorld;
        // Thermal properties of every draw, null without a thermal material.
        private MaterialPropertyBlock _properties;
        private TerrainCoordinator _coordinator;
        private GpuTerrainRenderer _terrain;
        // Each house is 12 edges, 24 points.
        private Vector3[] _gizmoLines;
        private static readonly Plane[] FrustumPlanes = new Plane[6];

        public int tileCount => _tiles.Count;

        public int houseCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles.Values)
                    count += tile.houses.Length;
                return count;
            }
        }

        public int buildingCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles.Values)
                    count += tile.buildingCount;
                return count;
            }
        }

        public int cellCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles.Values)
                    count += tile.cells.Count;
                return count;
            }
        }

        private TerrainCoordinator coordinator => _coordinator != null ? _coordinator : _coordinator = GetComponent<TerrainCoordinator>();
        private float meterScale => coordinator != null && coordinator.terrainConfig != null ? coordinator.terrainConfig.GetMeterScale() : 1f;
        // Its earth curvature lowers the buildings, none without it.
        private GpuTerrainRenderer terrain => _terrain != null ? _terrain : _terrain = GetComponent<GpuTerrainRenderer>();

        private void OnEnable()
        {
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            if (coordinator != null && gameObject.scene.IsValid())
                coordinator.ReplayContent(this);
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            // The meshes are not assets, nothing would free them after a domain reload.
            RemoveAllTiles();
        }

        /// <summary>
        /// Builds every house of the tile with a hidden copy of <see cref="_buildingPrefab"/> and merges them into one mesh
        /// per cell with a submesh per material. The same baked houses and prefab give the same buildings.
        /// </summary>
        public void AddTile(TileContent tile)
        {
            RemoveTile(tile.key);
            if (tile.houses == null || tile.houses.Length == 0)
                return;
            if (_buildingPrefab == null || _buildingPrefab.buildingAsset == null)
            {
                Logger.Logger.LogError(_buildingPrefab == null
                    ? "Building prefab is null, no buildings are drawn"
                    : $"Building prefab {_buildingPrefab.name} has no building asset, no buildings are drawn", "ProcGen", this);
                return;
            }

            var buildings = new TileBuildings { houses = new House[tile.houses.Length] };
            for (int i = 0; i < tile.houses.Length; i++)
                buildings.houses[i] = tile.space.ToHouse(tile.houses[i]);

            // Building modules are in metres, the scale brings them to Unity units so the box size is passed in metres.
            float meterScale = tile.space.meterScale;
            float cellSize = _cellSize * meterScale;
            int minFloors = Mathf.Max(1, Mathf.Min(_floorRange.x, _floorRange.y));
            int maxFloors = Mathf.Max(1, Mathf.Max(_floorRange.x, _floorRange.y));

            // Cell -> material -> houses' submeshes drawn with it, materials in first use order.
            var cells = new Dictionary<Vector2Int, (List<Material> materials, List<List<CombineInstance>> parts)>();
            var houseMeshes = new List<Mesh>(buildings.houses.Length);
            // Never saved or shown, its Update never runs before it is destroyed below.
            ProceduralBuildingDrawer builder = Instantiate(_buildingPrefab);
            builder.gameObject.hideFlags = HideFlags.HideAndDontSave;
            try
            {
                for (int i = 0; i < buildings.houses.Length; i++)
                {
                    House house = buildings.houses[i];
                    // Own generator per house, the drawer reseeds UnityEngine.Random on every rebuild.
                    var random = new System.Random(unchecked((int)tile.houses[i].seed));
                    builder.floors = random.Next(minFloors, maxFloors + 1);
                    builder.seed = random.Next();
                    builder.setRectangle(house.size / meterScale);
                    Mesh houseMesh = builder.bakeMesh(out Material[] materials);
                    if (houseMesh == null)
                        continue;
                    houseMeshes.Add(houseMesh);

                    Matrix4x4 matrix = Matrix4x4.TRS(house.center, house.rotation, Vector3.one * meterScale);
                    var key = new Vector2Int(Mathf.FloorToInt(house.center.x / cellSize), Mathf.FloorToInt(house.center.z / cellSize));
                    if (!cells.TryGetValue(key, out var cell))
                    {
                        cell = (new List<Material>(), new List<List<CombineInstance>>());
                        cells[key] = cell;
                    }
                    for (int submesh = 0; submesh < materials.Length; submesh++)
                    {
                        int index = cell.materials.IndexOf(materials[submesh]);
                        if (index < 0)
                        {
                            index = cell.materials.Count;
                            cell.materials.Add(materials[submesh]);
                            cell.parts.Add(new List<CombineInstance>());
                        }
                        cell.parts[index].Add(new CombineInstance { mesh = houseMesh, subMeshIndex = submesh, transform = matrix });
                    }
                }

                foreach (var pair in cells)
                {
                    var cell = new BuildingCell
                    {
                        mesh = MeshBuilderHelper.combineIntoSubmeshes(pair.Value.parts, $"Buildings {tile.key.zoom}-{tile.key.x}-{tile.key.y} {pair.Key}"),
                        materials = pair.Value.materials.ToArray(),
                    };
                    cell.mesh.hideFlags = HideFlags.HideAndDontSave;
                    // Only drawn from now on, frees the CPU copy.
                    cell.mesh.UploadMeshData(true);
                    cell.worldBounds = TreeGenerator.TransformBounds(_cellsLocalToWorld, cell.mesh.bounds);
                    buildings.cells.Add(cell);
                }
            }
            finally
            {
                // Not deferred, a play mode Destroy would let its Update draw the last house for a frame.
                DestroyImmediate(builder.gameObject);
                foreach (var mesh in houseMeshes)
                    DestroyUnityObject(mesh);
            }

            buildings.buildingCount = houseMeshes.Count;
            _tiles[tile.key] = buildings;
            if (_cellsLocalToWorld != transform.localToWorldMatrix)
                UpdateWorldBounds();
            _gizmoLines = null;
        }

        public void RemoveTile(TileBounds key)
        {
            if (!_tiles.TryGetValue(key, out var tile))
                return;
            foreach (var cell in tile.cells)
                DestroyUnityObject(cell.mesh);
            _tiles.Remove(key);
            _gizmoLines = null;
        }

        public void RemoveAllTiles()
        {
            foreach (var tile in _tiles.Values)
            {
                foreach (var cell in tile.cells)
                    DestroyUnityObject(cell.mesh);
            }
            _tiles.Clear();
            _gizmoLines = null;
        }

        private static void DestroyUnityObject(UnityEngine.Object obj)
        {
            if (obj == null)
                return;
            if (Application.isPlaying)
                Destroy(obj);
            else
                DestroyImmediate(obj);
        }

        private void UpdateWorldBounds()
        {
            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            foreach (var tile in _tiles.Values)
            {
                foreach (var cell in tile.cells)
                    cell.worldBounds = TreeGenerator.TransformBounds(localToWorld, cell.mesh.bounds);
            }
            _cellsLocalToWorld = localToWorld;
        }

        /// <summary>
        /// Draws the cells in view of <paramref name="camera"/> and within <see cref="_maxDrawDistance"/>, one draw per
        /// cell and material. A cell is one merged mesh, so it is lowered as a whole by the terrain's earth curvature at
        /// its centre, as seen from this camera; within a cell the drop varies by centimetres at the draw distance.
        /// </summary>
        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (_tiles.Count == 0 || camera.cameraType == CameraType.Preview)
                return;
            if (transform.localToWorldMatrix != _cellsLocalToWorld)
                UpdateWorldBounds();

            GeometryUtility.CalculateFrustumPlanes(camera, FrustumPlanes);
            Vector3 cameraPosition = camera.transform.position;
            float maxDistance = _maxDrawDistance * meterScale;
            float maxDistanceSqr = maxDistance * maxDistance;
            var renderParams = new RenderParams
            {
                camera = camera,
                // The building GameObjects had the prefab's layer.
                layer = _buildingPrefab != null ? _buildingPrefab.gameObject.layer : gameObject.layer,
                // Same as a MeshRenderer, 0 would hide the buildings from passes that filter by layer.
                renderingLayerMask = RenderingLayerMask.defaultRenderingLayerMask,
                shadowCastingMode = ShadowCastingMode.On,
                receiveShadows = true,
                matProps = ThermalProperties(),
            };
            GpuTerrainRenderer terrain = this.terrain;

            foreach (var tile in _tiles.Values)
            {
                foreach (var cell in tile.cells)
                {
                    if (cell.worldBounds.SqrDistance(cameraPosition) > maxDistanceSqr)
                        continue;
                    float drop = terrain != null ? terrain.CurvatureDrop(cameraPosition, cell.worldBounds.center) : 0;
                    Bounds bounds = cell.worldBounds;
                    bounds.center -= new Vector3(0, drop, 0);
                    if (!GeometryUtility.TestPlanesAABB(FrustumPlanes, bounds))
                        continue;
                    renderParams.worldBounds = bounds;
                    Matrix4x4 localToWorld = _cellsLocalToWorld;
                    localToWorld.m13 -= drop;
                    for (int submesh = 0; submesh < cell.materials.Length; submesh++)
                    {
                        // Deleted since the bake.
                        if (cell.materials[submesh] == null)
                            continue;
                        renderParams.material = cell.materials[submesh];
                        Graphics.RenderMesh(renderParams, cell.mesh, submesh, localToWorld);
                    }
                }
            }
        }

        /// <summary>
        /// The thermal pass replaces every material with Thermal/Base and reads the per draw property block, so every
        /// draw carries the prefab's thermal material like the building drawers did. Refilled every frame so edits to
        /// it show up without rebuilding, null without one.
        /// </summary>
        private MaterialPropertyBlock ThermalProperties()
        {
            ThermalMaterial thermalMaterial = _buildingPrefab != null ? _buildingPrefab.thermalMaterial : null;
            if (thermalMaterial == null)
                return null;
            if (_properties == null)
                _properties = new MaterialPropertyBlock();
            thermalMaterial.ApplyTo(_properties);
            return _properties;
        }

        private void OnDrawGizmosSelected()
        {
            if (_tiles.Count == 0)
                return;

            // One line list for all boxes, stays fast for large house counts.
            if (_gizmoLines == null)
            {
                _gizmoLines = new Vector3[houseCount * 24];
                var corners = new Vector3[8];
                Vector3 up = Vector3.up * (_gizmoHeight * meterScale);
                int line = 0;
                foreach (var tile in _tiles.Values)
                {
                    foreach (House house in tile.houses)
                    {
                        Vector3 halfX = house.rotation * Vector3.right * (house.size.x / 2);
                        Vector3 halfZ = house.rotation * Vector3.forward * (house.size.y / 2);
                        // Bottom ring 0-3, top ring 4-7.
                        corners[0] = house.center - halfX - halfZ;
                        corners[1] = house.center + halfX - halfZ;
                        corners[2] = house.center + halfX + halfZ;
                        corners[3] = house.center - halfX + halfZ;
                        for (int c = 0; c < 4; c++)
                            corners[c + 4] = corners[c] + up;

                        for (int c = 0; c < 4; c++)
                        {
                            int next = (c + 1) % 4;
                            _gizmoLines[line++] = corners[c];
                            _gizmoLines[line++] = corners[next];
                            _gizmoLines[line++] = corners[c + 4];
                            _gizmoLines[line++] = corners[next + 4];
                            _gizmoLines[line++] = corners[c];
                            _gizmoLines[line++] = corners[c + 4];
                        }
                    }
                }
            }
            Gizmos.color = _gizmoColor;
            Gizmos.matrix = transform.localToWorldMatrix;
            Gizmos.DrawLineList(_gizmoLines);
            Gizmos.matrix = Matrix4x4.identity;
        }

        private void OnValidate()
        {
            // Rebuild the gizmo lines with the new height.
            _gizmoLines = null;
        }
    }
}
