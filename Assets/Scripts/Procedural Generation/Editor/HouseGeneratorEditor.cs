using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    [CustomEditor(typeof(HouseGenerator))]
    public class HouseGeneratorEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();
            var houseGenerator = (HouseGenerator)target;
            var coordinator = houseGenerator.GetComponent<TerrainCoordinator>();
            if (coordinator == null)
            {
                EditorGUILayout.HelpBox("Draws the houses of the tiles a TerrainCoordinator on this object streams in, there is none.", MessageType.Warning);
                return;
            }
            EditorGUILayout.LabelField("Houses", $"{houseGenerator.houseCount} in {houseGenerator.tileCount} tiles");
            EditorGUILayout.LabelField("Buildings", $"{houseGenerator.buildingCount} in {houseGenerator.cellCount} cells");
            if (GUILayout.Button(new GUIContent("Rebuild Buildings", "Builds the buildings of the streamed in tiles again, after the settings changed.")))
            {
                coordinator.RebuildLayer(houseGenerator);
                SceneView.RepaintAll();
            }
        }
    }
}
