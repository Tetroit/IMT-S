using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    [CustomEditor(typeof(TerrainAppearance))]
    public class TerrainAppearanceEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();
            var appearance = (TerrainAppearance)target;
            var coordinator = appearance.GetComponent<TerrainCoordinator>();
            var area = coordinator != null ? coordinator.area : null;
            if (area == null)
            {
                EditorGUILayout.HelpBox("The terrain classes of the baked area are listed here once a TerrainCoordinator " +
                                        "on this object has one.", MessageType.Info);
                return;
            }

            GUILayout.Space(10);
            EditorGUILayout.LabelField($"Terrain classes of the area ({area.palette.Count})", EditorStyles.boldLabel);
            using (new GUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label("Class", GUILayout.Width(150));
                GUILayout.Label("Color", GUILayout.Width(50));
                GUILayout.Label("UV", GUILayout.Width(90));
                GUILayout.Label("Surface group");
            }
            for (int i = 0; i < area.palette.Count; i++)
            {
                GpuTerrainClassKey key = area.palette[i];
                GpuTerrainClassInfo info = appearance.GetClassInfo(key, area.paletteColors[i]);
                using (new GUILayout.HorizontalScope())
                {
                    string label = key.agriculture
                        ? $"{key.segId} agriculture #{key.agricultureColor.r:X2}{key.agricultureColor.g:X2}{key.agricultureColor.b:X2}"
                        : $"{key.segId}";
                    GUILayout.Label(label, GUILayout.Width(150));
                    Rect swatch = GUILayoutUtility.GetRect(50, EditorGUIUtility.singleLineHeight, GUILayout.Width(50));
                    EditorGUI.DrawRect(swatch, info.color);
                    GUILayout.Label(info.propertyUV.ToString(), GUILayout.Width(90));
                    GUILayout.Label(info.surfaceGroup.ToString());
                }
            }
        }
    }
}
