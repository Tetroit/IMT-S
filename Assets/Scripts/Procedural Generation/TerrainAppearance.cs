using System.Collections.Generic;
using IMT.Thermal;
using UnityEngine;

namespace ProceduralGeneration
{
    /// <summary>
    /// How the <see cref="GpuTerrainRenderer"/> next to it draws each terrain class of the baked area: the thermal
    /// material whose property map (spritesheet) the classes pick cells of, and per segment or agriculture color its
    /// cell and how it meets the air.
    /// </summary>
    public class TerrainAppearance : MonoBehaviour
    {
        [Header("Thermal")]
        [Tooltip("The terrain's thermal material: its property map is the spritesheet the UVs below pick cells of.")]
        [SerializeField] private ThermalMaterial _thermalMaterial;
        [Tooltip("Spritesheet cell of segments without an entry.")]
        [SerializeField] private Vector2 _defaultUV;
        [Tooltip("Spritesheet cell per segment id.")]
        [SerializeField] private Dictionary<int, Vector2> _segmentUVs = new Dictionary<int, Vector2>();
        [Tooltip("Spritesheet cell per agriculture color (the bake settings' agriculture colors), colors without an " +
                 "entry use their segment's UV.")]
        [SerializeField] private Dictionary<Color32, Vector2> _agricultureUVs = new Dictionary<Color32, Vector2>();
        [Tooltip("How each segment meets the air (roads Ground/Paving, fields Ground/Crops, ...), agriculture colors " +
                 "use their segment's. Segments without an entry use the default group.")]
        [SerializeField] private Dictionary<int, ThermalSurfaceGroup> _segmentSurfaceGroups = new Dictionary<int, ThermalSurfaceGroup>();
        [Tooltip("Surface group of segments without an entry.")]
        [SerializeField] private ThermalSurfaceGroup _defaultSurfaceGroup = ThermalSurfaceGroup.Object;

        /// <summary>The terrain's thermal material, see <see cref="_thermalMaterial"/>.</summary>
        public ThermalMaterial thermalMaterial => _thermalMaterial;

        public Vector2 GetUV(int segId) => _segmentUVs.TryGetValue(segId, out var uv) ? uv : _defaultUV;

        public ThermalSurfaceGroup GetSurfaceGroup(int segId) =>
            _segmentSurfaceGroups.TryGetValue(segId, out var group) ? group : _defaultSurfaceGroup;

        /// <summary>What a terrain class is drawn with, <paramref name="color"/> is its baked visual color.</summary>
        public GpuTerrainClassInfo GetClassInfo(GpuTerrainClassKey key, Color color) => new GpuTerrainClassInfo
        {
            propertyUV = key.agriculture && _agricultureUVs.TryGetValue(key.agricultureColor, out var uv) ? uv : GetUV(key.segId),
            surfaceGroup = GetSurfaceGroup(key.segId),
            color = color,
        };

        /// <summary>What a terrain class is drawn with when there is no <see cref="TerrainAppearance"/>.</summary>
        public static GpuTerrainClassInfo DefaultClassInfo(Color color) => new GpuTerrainClassInfo
        {
            propertyUV = Vector2.zero,
            surfaceGroup = ThermalSurfaceGroup.Object,
            color = color,
        };
    }
}
