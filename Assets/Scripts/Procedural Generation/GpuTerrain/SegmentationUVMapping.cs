using System.Collections.Generic;
using IMT.Thermal;
using UnityEngine;

namespace ProceduralGeneration
{
    /// <summary>
    /// Where each terrain class of the GPU terrain reads the thermal material's property map (spritesheet), and how it
    /// meets the air. A class reads a rectangle of the sheet, repeated over the ground every <see cref="tileMetres"/>,
    /// so the texture density is the same on every tile zoom. Assigned to <see cref="GpuTerrainRenderer"/>'s
    /// Segmentation Map, the thermal material itself is the renderer's.
    /// </summary>
    [CreateAssetMenu(menuName = "Procedural Generation/Segmentation UV Mapping")]
    public class SegmentationUVMapping : ScriptableObject
    {
        [Tooltip("Ground metres one repeat of a class's rectangle covers.")]
        [Min(0.01f)]
        [SerializeField] private float _tileMetres = 10f;

        // Top-left origin, as image editors and sprite sheets measure: x right, y down, both 0-1 of the sheet.
        // GpuTerrainRenderer turns them into the shader's bottom-left UV.
        [Header("Property map rectangles (0-1 of the sheet, origin top-left, y down)")]
        [Tooltip("Rectangle of segments without an entry.")]
        [SerializeField] private Rect _defaultRect = new Rect(0, 0, 1, 1);
        [Tooltip("Rectangle per segment id.")]
        [SerializeField] private Dictionary<int, Rect> _segmentRects = new Dictionary<int, Rect>();
        [Tooltip("Rectangle per agriculture color (the bake settings' agriculture colors), colors without an entry " +
                 "use their segment's rectangle.")]
        [SerializeField] private Dictionary<Color32, Rect> _agricultureRects = new Dictionary<Color32, Rect>();

        [Header("Surface groups")]
        [Tooltip("How each segment meets the air (roads Ground/Paving, fields Ground/Crops, ...), agriculture colors " +
                 "use their segment's. Segments without an entry use the default group.")]
        [SerializeField] private Dictionary<int, ThermalSurfaceGroup> _segmentSurfaceGroups = new Dictionary<int, ThermalSurfaceGroup>();
        [Tooltip("Surface group of segments without an entry.")]
        [SerializeField] private ThermalSurfaceGroup _defaultSurfaceGroup = ThermalSurfaceGroup.Object;

        public float tileMetres => _tileMetres;

        public Rect GetRect(int segId) => _segmentRects.TryGetValue(segId, out var rect) ? rect : _defaultRect;

        public ThermalSurfaceGroup GetSurfaceGroup(int segId) =>
            _segmentSurfaceGroups.TryGetValue(segId, out var group) ? group : _defaultSurfaceGroup;

        /// <summary>What a terrain class is drawn with, <paramref name="color"/> is its baked visual color.</summary>
        public GpuTerrainClassInfo GetClassInfo(GpuTerrainClassKey key, Color color) => new GpuTerrainClassInfo
        {
            propertyRect = key.agriculture && _agricultureRects.TryGetValue(key.agricultureColor, out var rect) ? rect : GetRect(key.segId),
            surfaceGroup = GetSurfaceGroup(key.segId),
            color = color,
        };

        /// <summary>What a terrain class is drawn with without a mapping: the whole sheet, Object/Masonry.</summary>
        public static GpuTerrainClassInfo DefaultClassInfo(Color color) => new GpuTerrainClassInfo
        {
            propertyRect = new Rect(0, 0, 1, 1),
            surfaceGroup = ThermalSurfaceGroup.Object,
            color = color,
        };
    }
}
