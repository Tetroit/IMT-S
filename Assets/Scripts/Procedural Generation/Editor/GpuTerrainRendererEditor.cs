using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    [CustomEditor(typeof(GpuTerrainRenderer))]
    public class GpuTerrainRendererEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();
            var renderer = (GpuTerrainRenderer)target;
            if (renderer.thermalMaterial == null)
                EditorGUILayout.HelpBox("No thermal material: the thermal camera sees the terrain with the shader's default values.", MessageType.Warning);
            else if (renderer.thermalMaterial.m_PropertyMap == null)
                EditorGUILayout.HelpBox($"Thermal material {renderer.thermalMaterial.name} has no property map, the rectangles have nothing to read.", MessageType.Warning);
            if (renderer.segmentationMap == null)
                EditorGUILayout.HelpBox("No segmentation map: every class reads the whole property map as Object/Masonry.", MessageType.Warning);

            var area = renderer.area;
            if (area == null)
                return;
            GUILayout.Space(10);
            EditorGUILayout.LabelField($"Terrain classes of the area ({area.palette.Count})", EditorStyles.boldLabel);
            using (new GUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label("Class", GUILayout.Width(150));
                GUILayout.Label("Color", GUILayout.Width(40));
                GUILayout.Label("Rect (x, y, w, h), top-left", GUILayout.Width(170));
                GUILayout.Label("Surface group");
            }
            for (int i = 0; i < area.palette.Count; i++)
            {
                GpuTerrainClassKey key = area.palette[i];
                GpuTerrainClassInfo info = renderer.segmentationMap != null
                    ? renderer.segmentationMap.GetClassInfo(key, area.paletteColors[i])
                    : SegmentationUVMapping.DefaultClassInfo(area.paletteColors[i]);
                using (new GUILayout.HorizontalScope())
                {
                    string label = key.agriculture
                        ? $"{key.segId} agriculture #{key.agricultureColor.r:X2}{key.agricultureColor.g:X2}{key.agricultureColor.b:X2}"
                        : key.segId.ToString();
                    GUILayout.Label(label, GUILayout.Width(150));
                    Rect swatch = GUILayoutUtility.GetRect(40, EditorGUIUtility.singleLineHeight, GUILayout.Width(40));
                    EditorGUI.DrawRect(swatch, info.color);
                    Rect r = info.propertyRect;
                    GUILayout.Label($"{r.x:0.###}, {r.y:0.###}, {r.width:0.###}, {r.height:0.###}", GUILayout.Width(170));
                    GUILayout.Label(info.surfaceGroup.ToString());
                }
            }
        }
    }
}
