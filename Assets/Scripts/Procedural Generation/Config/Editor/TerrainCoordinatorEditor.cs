using System.Collections.Generic;
using ProceduralGeneration.ImageProcessing;
using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    [CustomEditor(typeof(TerrainCoordinator))]
    public class TerrainCoordinatorEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();
            var coordinator = (TerrainCoordinator)target;
            TerrainConfig config = coordinator.terrainConfig;

            GUILayout.Space(10);
            EditorGUILayout.LabelField("Area", EditorStyles.boldLabel);
            var area = coordinator.area;
            if (area == null)
                EditorGUILayout.HelpBox(coordinator.areaError ?? "No area", MessageType.Info);
            else
            {
                EditorGUILayout.LabelField("Folder", coordinator.bakedRoot, EditorStyles.miniLabel);
                EditorGUILayout.LabelField("Tiles", $"{area.tiles.Count}, {coordinator.contentTileCount} with content, {coordinator.loadingTileCount} loading");
                EditorGUILayout.LabelField("Terrain classes", area.palette.Count.ToString());
            }
            if (GUILayout.Button(new GUIContent("Reload Area", "Reads area.index again and streams every tile in again, after the tile files changed.")))
            {
                coordinator.ReloadArea();
                SceneView.RepaintAll();
            }

            GUILayout.Space(10);
            EditorGUILayout.LabelField("Bake", EditorStyles.boldLabel);
            string invalid = AreaBakeRunner.Validate(config);
            if (invalid != null)
                EditorGUILayout.HelpBox(invalid, MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            using (new EditorGUI.DisabledScope(invalid != null || config.tiles.Count == 0))
            {
                if (GUILayout.Button(new GUIContent(invalid == null ? $"Bake Area ({config.tiles.Count} tiles)" : "Bake Area",
                        "Bakes the sections of every terrain config tile whose inputs or settings changed, then rebuilds the area index.")))
                    Bake(coordinator, false);
                if (GUILayout.Button(new GUIContent("Force Rebake", "Rebuilds every section of every tile.")))
                    Bake(coordinator, true);
            }
            using (new EditorGUI.DisabledScope(invalid != null))
            {
                if (GUILayout.Button(new GUIContent("Rebuild Index", "Rebuilds area.index from the tile files, without the downloaded data.")))
                {
                    AreaBakeRunner.RebuildIndex(config);
                    coordinator.ReloadArea();
                    SceneView.RepaintAll();
                }
            }

            OldTilesGUI(coordinator);
        }

        private static void Bake(TerrainCoordinator coordinator, bool force)
        {
            AreaBakeRunner.BakeArea(coordinator.terrainConfig, force);
            coordinator.ReloadArea();
            SceneView.RepaintAll();
        }

        /// <summary>
        /// Tile objects spawned by the old per tile pipeline, saved in the scene. Nothing uses them any more.
        /// </summary>
        private static void OldTilesGUI(TerrainCoordinator coordinator)
        {
            var oldTiles = new List<GameObject>();
            foreach (Transform child in coordinator.transform)
            {
                if (child.GetComponent<TerrainAppearance>() != null || child.GetComponent<HouseGenerator>() != null
                    || child.GetComponent<TreeGenerator>() != null || child.GetComponent<RoadNetworkBuilder>() != null)
                    oldTiles.Add(child.gameObject);
            }
            if (oldTiles.Count == 0)
                return;
            GUILayout.Space(10);
            EditorGUILayout.HelpBox($"{oldTiles.Count} tile objects from the old per tile pipeline are children of this " +
                                    "object. The baked area is drawn without them, they only take space in the scene.", MessageType.Warning);
            if (GUILayout.Button($"Delete {oldTiles.Count} Old Tile Objects"))
            {
                foreach (var tile in oldTiles)
                    Undo.DestroyObjectImmediate(tile);
            }
        }
    }
}
