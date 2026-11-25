using System.Collections.Generic;
using IMT.Thermal;
using ProceduralGeneration.Baking;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProceduralGeneration
{
    /// <summary>
    /// Draws the baked trees of the tiles the <see cref="TerrainCoordinator"/> on this object streams in, with GPU
    /// instancing, no GameObject per tree. Trees are grouped in the bake's cells, a cell is skipped per camera when it
    /// is out of view or further than <see cref="_maxDrawDistance"/>.
    /// </summary>
    [ExecuteAlways]
    public class TreeGenerator : MonoBehaviour, ITileContentLayer
    {
        [Header("Trees")]
        [Tooltip("Tree meshes, every tree picks one with its baked variant. Every submesh is drawn with the tree material.")]
        [SerializeField] private List<Mesh> _treeMeshes = new List<Mesh>();
        [Tooltip("Material of every tree mesh, GPU instancing must be enabled on it.")]
        [SerializeField] private Material _treeMaterial;
        [Tooltip("Thermal properties of the trees, passed to every draw like a ThermalObject. Empty = the thermal shader's defaults.")]
        [SerializeField] private ThermalMaterial _thermalMaterial;
        [Tooltip("Uniform scale range of a tree, in metres per mesh unit, picked by its baked scale.")]
        [SerializeField] private Vector2 _sizeRange = new Vector2(5f, 10f);

        [Header("Level Of Detail")]
        [Tooltip("Trees further from the camera than this are not drawn, in metres.")]
        [Min(0f)]
        [SerializeField] private float _maxDrawDistance = 2000f;

        [Header("Gizmos")]
        [SerializeField] private Color _gizmoColor = new Color(0.1f, 0.8f, 0.2f);
        [Tooltip("Height of the line drawn on every tree, in metres.")]
        [Min(0f)]
        [SerializeField] private float _gizmoHeight = 5f;

        // Instances per draw call, the instancing limit of most platforms.
        private const int MaxInstancesPerDraw = 1023;

        private class TreeBatch
        {
            public Mesh mesh;
            // Coordinator space, world is recomputed from it when the transform moves.
            public Matrix4x4[] local;
            public Matrix4x4[] world;
            // World lowered onto the curved terrain, refilled per camera.
            public Matrix4x4[] curved;
        }

        private class TreeCell
        {
            public Bounds localBounds;
            public Bounds worldBounds;
            public readonly List<TreeBatch> batches = new List<TreeBatch>();
        }

        private class TileTrees
        {
            public readonly List<TreeCell> cells = new List<TreeCell>();
            public int count;
        }

        // Nothing is serialized, the tiles stream in again after a domain reload or scene load.
        private readonly Dictionary<TileBounds, TileTrees> _tiles = new Dictionary<TileBounds, TileTrees>();
        private Matrix4x4 _cellsLocalToWorld;
        // Thermal properties of every draw, null without a thermal material.
        private MaterialPropertyBlock _properties;
        private TerrainCoordinator _coordinator;
        private GpuTerrainRenderer _terrain;
        // Tree i is drawn as the line [2i, 2i+1], in coordinator space.
        private Vector3[] _gizmoLines;
        private static readonly Plane[] FrustumPlanes = new Plane[6];

        public int tileCount => _tiles.Count;

        public int treeCount
        {
            get
            {
                int count = 0;
                foreach (var tile in _tiles.Values)
                    count += tile.count;
                return count;
            }
        }

        private TerrainCoordinator coordinator => _coordinator != null ? _coordinator : _coordinator = GetComponent<TerrainCoordinator>();
        private float meterScale => coordinator != null && coordinator.terrainConfig != null ? coordinator.terrainConfig.GetMeterScale() : 1f;
        // Its earth curvature lowers the trees, none without it.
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
            RemoveAllTiles();
        }

        /// <summary>
        /// Instanced trees on the tile's baked trees: the baked variant picks the mesh of <see cref="_treeMeshes"/> and
        /// the baked scale the size in <see cref="_sizeRange"/>.
        /// </summary>
        public void AddTile(TileContent tile)
        {
            RemoveTile(tile.key);
            BakedTrees baked = tile.trees;
            if (baked == null || baked.trees.Length == 0)
                return;
            if (_treeMaterial == null || !_treeMaterial.enableInstancing)
            {
                Logger.Logger.LogError(_treeMaterial == null
                    ? "Tree material is null, no trees are drawn"
                    : $"Tree material {_treeMaterial.name} has GPU instancing disabled, enable it to draw the trees", "ProcGen", this);
                return;
            }
            var meshes = _treeMeshes.FindAll(m => m != null);
            if (meshes.Count == 0)
            {
                Logger.Logger.LogError($"No tree meshes, no trees are drawn", "ProcGen", this);
                return;
            }
            // Distance from the mesh origin to its furthest bounds corner, unscaled.
            var radii = meshes.ConvertAll(m => m.bounds.center.magnitude + m.bounds.extents.magnitude);

            float meterScale = tile.space.meterScale;
            var trees = new TileTrees { count = baked.trees.Length };
            var matrices = new List<Matrix4x4>[meshes.Count];
            for (int c = 0; c + 1 < baked.cellStart.Length; c++)
            {
                int start = baked.cellStart[c], end = baked.cellStart[c + 1];
                if (start == end)
                    continue;
                var cell = new TreeCell();
                bool first = true;
                for (int i = start; i < end; i++)
                {
                    BakedTree tree = baked.trees[i];
                    Vector3 position = tile.space.ToUnity(baked.U(tree), baked.V(tree), baked.Height(tree));
                    float size = Mathf.Lerp(_sizeRange.x, _sizeRange.y, tree.scale / 255f) * meterScale;
                    int mesh = tree.variant * meshes.Count / 256;
                    // Sphere around the origin, covers the mesh in any rotation.
                    var treeBounds = new Bounds(position, Vector3.one * (2 * radii[mesh] * size));
                    if (first)
                        cell.localBounds = treeBounds;
                    else
                        cell.localBounds.Encapsulate(treeBounds);
                    first = false;
                    (matrices[mesh] ??= new List<Matrix4x4>()).Add(Matrix4x4.TRS(position, Quaternion.identity, Vector3.one * size));
                }
                for (int mesh = 0; mesh < meshes.Count; mesh++)
                {
                    if (matrices[mesh] == null || matrices[mesh].Count == 0)
                        continue;
                    var local = matrices[mesh].ToArray();
                    cell.batches.Add(new TreeBatch
                    {
                        mesh = meshes[mesh],
                        local = local,
                        world = new Matrix4x4[local.Length],
                        curved = new Matrix4x4[local.Length],
                    });
                    matrices[mesh].Clear();
                }
                UpdateWorldMatrices(cell, transform.localToWorldMatrix);
                trees.cells.Add(cell);
            }
            _tiles[tile.key] = trees;
            if (_cellsLocalToWorld != transform.localToWorldMatrix)
                UpdateWorldMatrices();
            _gizmoLines = null;
        }

        public void RemoveTile(TileBounds key)
        {
            if (_tiles.Remove(key))
                _gizmoLines = null;
        }

        public void RemoveAllTiles()
        {
            _tiles.Clear();
            _gizmoLines = null;
        }

        private void UpdateWorldMatrices()
        {
            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            foreach (var tile in _tiles.Values)
            {
                foreach (var cell in tile.cells)
                    UpdateWorldMatrices(cell, localToWorld);
            }
            _cellsLocalToWorld = localToWorld;
        }

        private static void UpdateWorldMatrices(TreeCell cell, Matrix4x4 localToWorld)
        {
            cell.worldBounds = TransformBounds(localToWorld, cell.localBounds);
            foreach (var batch in cell.batches)
            {
                for (int i = 0; i < batch.local.Length; i++)
                    batch.world[i] = localToWorld * batch.local[i];
            }
        }

        internal static Bounds TransformBounds(Matrix4x4 matrix, Bounds bounds)
        {
            Vector3 center = matrix.MultiplyPoint3x4(bounds.center);
            // Extents of the rotated box along the world axes.
            Vector3 extents = bounds.extents;
            Vector3 x = matrix.MultiplyVector(new Vector3(extents.x, 0, 0));
            Vector3 y = matrix.MultiplyVector(new Vector3(0, extents.y, 0));
            Vector3 z = matrix.MultiplyVector(new Vector3(0, 0, extents.z));
            Vector3 worldExtents = new Vector3(
                Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
                Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
                Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
            return new Bounds(center, worldExtents * 2);
        }

        /// <summary>
        /// Draws the cells in view of <paramref name="camera"/> and within <see cref="_maxDrawDistance"/>, every tree
        /// lowered by the terrain's earth curvature at its position, as seen from this camera.
        /// </summary>
        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            // The material may have been removed or lost its instancing since the trees were built.
            if (_tiles.Count == 0 || camera.cameraType == CameraType.Preview || _treeMaterial == null || !_treeMaterial.enableInstancing)
                return;
            if (transform.localToWorldMatrix != _cellsLocalToWorld)
                UpdateWorldMatrices();

            GeometryUtility.CalculateFrustumPlanes(camera, FrustumPlanes);
            Vector3 cameraPosition = camera.transform.position;
            float maxDistance = _maxDrawDistance * meterScale;
            float maxDistanceSqr = maxDistance * maxDistance;
            var renderParams = new RenderParams
            {
                camera = camera,
                layer = gameObject.layer,
                // Same as a MeshRenderer, 0 would hide the trees from passes that filter by layer.
                renderingLayerMask = RenderingLayerMask.defaultRenderingLayerMask,
                shadowCastingMode = ShadowCastingMode.On,
                receiveShadows = true,
                material = _treeMaterial,
                matProps = ThermalProperties(),
            };
            GpuTerrainRenderer terrain = this.terrain;

            foreach (var tile in _tiles.Values)
            {
                foreach (var cell in tile.cells)
                {
                    if (cell.worldBounds.SqrDistance(cameraPosition) > maxDistanceSqr)
                        continue;
                    Bounds bounds = terrain != null ? terrain.Curved(cell.worldBounds, cameraPosition) : cell.worldBounds;
                    if (!GeometryUtility.TestPlanesAABB(FrustumPlanes, bounds))
                        continue;
                    renderParams.worldBounds = bounds;
                    foreach (var batch in cell.batches)
                    {
                        // Deleted since the tile was built.
                        if (batch.mesh == null)
                            continue;
                        Matrix4x4[] matrices = terrain != null ? Curve(batch, terrain, cameraPosition) : batch.world;
                        for (int submesh = 0; submesh < batch.mesh.subMeshCount; submesh++)
                        {
                            for (int start = 0; start < matrices.Length; start += MaxInstancesPerDraw)
                            {
                                Graphics.RenderMeshInstanced(renderParams, batch.mesh, submesh, matrices,
                                    Mathf.Min(MaxInstancesPerDraw, matrices.Length - start), start);
                            }
                        }
                    }
                }
            }
        }

        /// <summary>The batch's world matrices with every tree lowered by the curvature drop at its origin.</summary>
        private static Matrix4x4[] Curve(TreeBatch batch, GpuTerrainRenderer terrain, Vector3 eye)
        {
            for (int i = 0; i < batch.world.Length; i++)
            {
                Matrix4x4 matrix = batch.world[i];
                matrix.m13 -= terrain.CurvatureDrop(eye, new Vector3(matrix.m03, matrix.m13, matrix.m23));
                batch.curved[i] = matrix;
            }
            return batch.curved;
        }

        /// <summary>
        /// The thermal pass reads the per draw property block. Refilled every frame so edits to the thermal material
        /// show up without rebuilding, null without one.
        /// </summary>
        private MaterialPropertyBlock ThermalProperties()
        {
            if (_thermalMaterial == null)
                return null;
            if (_properties == null)
                _properties = new MaterialPropertyBlock();
            _thermalMaterial.ApplyTo(_properties);
            return _properties;
        }

        private void OnDrawGizmosSelected()
        {
            if (_tiles.Count == 0)
                return;

            // One vertical line per tree, a line list stays fast for large tree counts.
            if (_gizmoLines == null)
            {
                Vector3 up = Vector3.up * (_gizmoHeight * meterScale);
                _gizmoLines = new Vector3[treeCount * 2];
                int line = 0;
                foreach (var tile in _tiles.Values)
                {
                    foreach (var cell in tile.cells)
                    {
                        foreach (var batch in cell.batches)
                        {
                            foreach (var matrix in batch.local)
                            {
                                Vector3 position = matrix.GetColumn(3);
                                _gizmoLines[line++] = position;
                                _gizmoLines[line++] = position + up;
                            }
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
