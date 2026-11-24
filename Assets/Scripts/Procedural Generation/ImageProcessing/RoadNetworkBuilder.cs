using System.Collections.Generic;
using ProceduralGeneration.Baking;
using UnityEngine;

namespace ProceduralGeneration.ImageProcessing
{
    /// <summary>
    /// Shows the baked road graph of the tiles the <see cref="TerrainCoordinator"/> on this object streams in: a
    /// LineRenderer per edge under one object per tile, never saved with the scene, and gizmos.
    /// </summary>
    [ExecuteAlways]
    public class RoadNetworkBuilder : MonoBehaviour, ITileContentLayer
    {
        [Tooltip("Spawns a LineRenderer per edge.")]
        public bool drawWithLineRenderers = true;
        [Tooltip("Draws every edge and node as gizmos while this object is selected. This will lag a lot.")]
        public bool drawGizmos = false;

        public Material lineMaterial;
        public float lineWidth = 0.15f;

        private class TileRoads
        {
            // Coordinator space, x and y are Unity x and z.
            public RoadGraph graph;
            public GameObject lines;
        }

        // Nothing is serialized, the tiles stream in again after a domain reload or scene load.
        private readonly Dictionary<TileBounds, TileRoads> _tiles = new Dictionary<TileBounds, TileRoads>();
        private TerrainCoordinator _coordinator;

        public int tileCount => _tiles.Count;

        /// <summary>Road graph of every tile with its roads streamed in, positions in the coordinator's space (x, z).</summary>
        public IEnumerable<RoadGraph> graphs
        {
            get
            {
                foreach (var tile in _tiles.Values)
                    yield return tile.graph;
            }
        }

        private TerrainCoordinator coordinator => _coordinator != null ? _coordinator : _coordinator = GetComponent<TerrainCoordinator>();

        private void OnEnable()
        {
            if (coordinator != null && gameObject.scene.IsValid())
                coordinator.ReplayContent(this);
        }

        private void OnDisable() => RemoveAllTiles();

        public void AddTile(TileContent tile)
        {
            RemoveTile(tile.key);
            if (tile.roads == null)
                return;
            TileSpace space = tile.space;
            var roads = new TileRoads { graph = tile.roads.ToGraph(p => space.ToUnityXZ(p.x, p.y)) };
            if (drawWithLineRenderers)
                roads.lines = SpawnLineRenderers(tile.key, roads.graph);
            _tiles[tile.key] = roads;
        }

        public void RemoveTile(TileBounds key)
        {
            if (!_tiles.TryGetValue(key, out var tile))
                return;
            DestroyObject(tile.lines);
            _tiles.Remove(key);
        }

        public void RemoveAllTiles()
        {
            foreach (var tile in _tiles.Values)
                DestroyObject(tile.lines);
            _tiles.Clear();
        }

        /// <summary>One object holding a LineRenderer per edge, at ground level 0 like the graph.</summary>
        private GameObject SpawnLineRenderers(TileBounds key, RoadGraph graph)
        {
            // Streamed content, never part of the scene file.
            const HideFlags flags = HideFlags.DontSave;
            var root = new GameObject($"Roads {key.zoom}-{key.x}-{key.y}") { hideFlags = flags };
            root.transform.SetParent(transform, false);
            foreach (var edge in graph.Edges)
            {
                var go = new GameObject($"Edge_{edge.Id}") { hideFlags = flags };
                go.transform.SetParent(root.transform, false);
                var lr = go.AddComponent<LineRenderer>();
                lr.useWorldSpace = false;
                lr.positionCount = edge.Points.Count;
                for (int i = 0; i < edge.Points.Count; i++)
                {
                    Vector2 p = edge.Points[i];
                    lr.SetPosition(i, new Vector3(p.x, 0f, p.y));
                }
                lr.widthMultiplier = lineWidth;
                if (lineMaterial != null)
                    lr.sharedMaterial = lineMaterial;
            }
            return root;
        }

        private static void DestroyObject(GameObject target)
        {
            if (target == null)
                return;
            if (Application.isPlaying)
                Destroy(target);
            else
                DestroyImmediate(target);
        }

        private void OnDrawGizmosSelected()
        {
            if (!drawGizmos || _tiles.Count == 0)
                return;
            Gizmos.matrix = transform.localToWorldMatrix;
            foreach (var tile in _tiles.Values)
            {
                Gizmos.color = Color.yellow;
                foreach (var edge in tile.graph.Edges)
                {
                    for (int i = 0; i < edge.Points.Count - 1; i++)
                    {
                        Vector2 a = edge.Points[i];
                        Vector2 b = edge.Points[i + 1];
                        Gizmos.DrawLine(new Vector3(a.x, 0f, a.y), new Vector3(b.x, 0f, b.y));
                    }
                }
                Gizmos.color = Color.red;
                foreach (var node in tile.graph.Nodes)
                    Gizmos.DrawSphere(new Vector3(node.Position.x, 0f, node.Position.y), lineWidth * 2f);
            }
            Gizmos.matrix = Matrix4x4.identity;
        }
    }
}
