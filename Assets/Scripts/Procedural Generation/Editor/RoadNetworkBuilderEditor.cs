using ProceduralGeneration.ImageProcessing;
using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    [CustomEditor(typeof(RoadNetworkBuilder))]
    public class RoadNetworkBuilderEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();
            var roadBuilder = (RoadNetworkBuilder)target;
            var coordinator = roadBuilder.GetComponent<TerrainCoordinator>();
            if (coordinator == null)
            {
                EditorGUILayout.HelpBox("Shows the roads of the tiles a TerrainCoordinator on this object streams in, there is none.", MessageType.Warning);
                return;
            }
            EditorGUILayout.LabelField("Tiles with roads", roadBuilder.tileCount.ToString());
            if (GUILayout.Button(new GUIContent("Rebuild Lines", "Spawns the line renderers of the streamed in tiles again, after the settings changed.")))
            {
                coordinator.RebuildLayer(roadBuilder);
                SceneView.RepaintAll();
            }
        }
    }
}
