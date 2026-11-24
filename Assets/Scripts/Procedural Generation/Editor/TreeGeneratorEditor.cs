using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    [CustomEditor(typeof(TreeGenerator))]
    public class TreeGeneratorEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();
            var treeGenerator = (TreeGenerator)target;
            var coordinator = treeGenerator.GetComponent<TerrainCoordinator>();
            if (coordinator == null)
            {
                EditorGUILayout.HelpBox("Draws the trees of the tiles a TerrainCoordinator on this object streams in, there is none.", MessageType.Warning);
                return;
            }
            EditorGUILayout.LabelField("Trees", $"{treeGenerator.treeCount} in {treeGenerator.tileCount} tiles");
            if (GUILayout.Button(new GUIContent("Rebuild Trees", "Builds the trees of the streamed in tiles again, after the settings changed.")))
            {
                coordinator.RebuildLayer(treeGenerator);
                SceneView.RepaintAll();
            }
        }
    }
}
