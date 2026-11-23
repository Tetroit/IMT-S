using System;
using UnityEngine;

namespace IMT.Thermal
{
    /// <summary>
    /// How a surface meets the air. Every surface shares one convection formula,
    /// h = √((0.84·|ΔT|^(1/3))² + (a·U10^b)²), and its group sets only a and b. Two kinds of group: objects standing
    /// in the wind, and the land surface, which is the ground and the vegetation on it, set by roughness and height.
    /// A road is land, not an object: to the air it is an extended flat surface, like a field.
    /// Objects come in two: masonry, the default, and thin - sheet metal, glass, vehicles - whose
    /// back face also trades heat with the air behind it.
    /// </summary>
    public enum ThermalSurfaceGroup
    {
        [InspectorName("Object/Masonry (houses, walls, props)")] Object = 0,
        [InspectorName("Object/Thin (sheet metal, glass, vehicles)")] ObjectThin = 1,
        [InspectorName("Ground/Paving")] Paving = 10,
        [InspectorName("Ground/Bare soil")] BareSoil = 11,
        [InspectorName("Ground/Grass")] Grass = 12,
        [InspectorName("Ground/Crops")] Crops = 13,
        [InspectorName("Vegetation/Hedge or shrub (~5 m)")] Hedge = 20,
        [InspectorName("Vegetation/Tree (~10 m)")] Tree = 21,
        [InspectorName("Vegetation/Forest (~20 m)")] Forest = 22,
    }

    public static class ThermalSurfaceGroups
    {
        /// <summary>
        /// The group's wind numbers: a in W m⁻² K⁻¹ per (m/s)^b, with U10 the 10 m open-terrain wind in m/s, the
        /// wind KNMI and ERA5-Land report.
        /// </summary>
        public static (float a, float b) Wind(ThermalSurfaceGroup group)
        {
            switch (group)
            {
                // Land, b = 1: a = ρc_p·k²/(ln(10/z0m)·ln(2/z0h)), wind at 10 m and air at 2 m, z0h = z0m/10 (FAO-56
                // form), ρc_p = 1200 J m⁻³ K⁻¹, k = 0.41. Paving and bare soil share z0m = 0.005 m; latent heat, which
                // is not modelled, would tell them apart, since only soil evaporates.
                case ThermalSurfaceGroup.Paving: return (3.200f, 1f);
                case ThermalSurfaceGroup.BareSoil: return (3.200f, 1f);
                case ThermalSurfaceGroup.Grass: return (5.340f, 1f);      // z0m 0.03 m
                case ThermalSurfaceGroup.Crops: return (8.267f, 1f);      // z0m 0.10 m

                // Vegetation, the crown as one surface, b = 1: the canopy's own bulk transfer, d = ⅔h and z0m = 0.1h
                // with z0h = z0m (closed canopies). U10 is taken up to a 40 m blending height over open terrain
                // (z0 0.03 m) and brought down over the canopy: a = ρc_p·k²·[ln(40/0.03)/ln(10/0.03)]/ln((40−d)/z0m)².
                case ThermalSurfaceGroup.Hedge: return (13.545f, 1f);     // h 5 m
                case ThermalSurfaceGroup.Tree: return (20.320f, 1f);      // h 10 m
                case ThermalSurfaceGroup.Forest: return (37.240f, 1f);    // h 20 m

                // Objects, masonry and thin alike: MoWiTT's windward fit against the 10 m wind, convection only
                // (Yazdanian & Klems, 1994).
                default: return (2.38f, 0.89f);
            }
        }

        /// <summary>
        /// 1 where the surface has a back face trading heat with the air behind it: thin objects, whose sheet loses
        /// heat on both faces. 0 for everything else, which drops the back face from the balance.
        /// </summary>
        public static float Back(ThermalSurfaceGroup group) => group == ThermalSurfaceGroup.ObjectThin ? 1f : 0f;

        /// <summary>
        /// The groups that store heat, in the order of their rows in the shader's history weights.
        /// Thin objects and vegetation have too little mass to matter (≤ 30 and 2 NETD) and stay steady state.
        /// </summary>
        public static readonly ThermalSurfaceGroup[] HistoryGroups =
        {
            ThermalSurfaceGroup.Object, ThermalSurfaceGroup.Paving, ThermalSurfaceGroup.BareSoil,
            ThermalSurfaceGroup.Grass, ThermalSurfaceGroup.Crops,
        };

        /// <summary>The group's row in the shader's history weights, or -1 for a group that stays steady state.</summary>
        public static int HistoryRow(ThermalSurfaceGroup group) => Array.IndexOf(HistoryGroups, group);

        /// <summary>
        /// Temporary: true once ThermalPhysics.hlsl computes latent heat (THERMAL_PHYSICS_LATENT). While false every
        /// group's vapour conductance reads 0, so the stored heat's H and every frame stay as they are.
        /// </summary>
        public static readonly bool Evaporates = false;

        /// <summary>The night's vapour conductance where stomata close in the dark, m/s: a surface resistance of
        /// 2000 s/m.</summary>
        public const float NightConductance = 1f / 2000f;

        /// <summary>GHI at which the stomata's light factor reaches half its rise, W/m².</summary>
        public const float LightHalf = 100f;

        /// <summary>The air's heat capacity per volume, ρc_p, J m⁻³ K⁻¹ (as in <see cref="Wind"/>).</summary>
        public const double AirHeatCapacity = 1200;

        /// <summary>The psychrometric constant γ at sea level, hPa/K: 0.665e-3 kPa⁻¹ · 101.325 kPa.</summary>
        public const double Psychrometric = 0.665e-3 * 101.325 * 10;

        /// <summary>The stomata's light factor, 0 in the dark to 1 at 1000 W/m²: GHI (1000 + K) / (1000 (GHI + K)),
        /// K = <see cref="LightHalf"/>.</summary>
        public static double LightFactor(double globalHorizontal) => globalHorizontal <= 0
            ? 0
            : globalHorizontal * (1000 + LightHalf) / (1000 * (globalHorizontal + LightHalf));

        /// <summary>
        /// The latent heat flux's own conductance, W m⁻² K⁻¹, as the stored heat's H counts it: how much more the
        /// surface loses per kelvin it warms, through evaporation, at the air temperature <paramref name="airK"/>
        /// and the wind's convection <paramref name="windCoeff"/> (a·U^b). The vapour conductance g =
        /// max(day · f(GHI), night), in series with the air's: g_c = h_w ρc_p g / (ρc_p g + h_w); then
        /// g_c · de_s/dT / γ. 0 for a group that holds no water. Without it H misses the evaporation and the
        /// stored heat lags too much: 33 against 11 NETD worst for grass, 56 against 23 for moist soil, a clear
        /// June day against a slab.
        /// </summary>
        public static double LatentConductance(ThermalSurfaceGroup group, double globalHorizontal, double windCoeff,
                                               double airK)
        {
            (float day, float night) = Vapour(group);
            if (day <= 0 || windCoeff <= 0)
                return 0;
            double g = Math.Max(day * LightFactor(globalHorizontal), night);
            double gc = windCoeff * AirHeatCapacity * g / (AirHeatCapacity * g + windCoeff);
            ThermalEnvironment.SaturationVapourPressure(airK, out double slope);
            return gc * slope / Psychrometric;
        }

        /// <summary>
        /// The group's vapour conductance, 1/r_s in m/s, by day (in full light) and by night: how freely water leaves
        /// it, in series with the air's own transfer. 0 for groups that hold no water (paving, objects), which
        /// neither evaporate nor take dew. Where stomata close in the dark the conductance is max(day · f(GHI),
        /// night), f(GHI) = GHI (1000 + K) / (1000 (GHI + K)), K = <see cref="LightHalf"/>; bare soil has none and
        /// keeps its day value. A typical well-watered value per group: r_s halved or doubled moves a surface by
        /// 20-69 NETD, against the 46-369 latent heat itself is worth.
        /// </summary>
        public static (float day, float night) Vapour(ThermalSurfaceGroup group)
        {
            if (!Evaporates)
                return (0f, 0f);
            switch (group)
            {
                case ThermalSurfaceGroup.Grass: return (1f / 70f, NightConductance);    // FAO-56's reference grass
                case ThermalSurfaceGroup.Crops: return (1f / 45f, NightConductance);    // ASCE's tall reference crop
                case ThermalSurfaceGroup.BareSoil: return (1f / 100f, 1f / 100f);       // moist soil, no stomata
                case ThermalSurfaceGroup.Hedge:
                case ThermalSurfaceGroup.Tree:
                case ThermalSurfaceGroup.Forest: return (1f / 100f, NightConductance);  // a canopy's bulk resistance
                default: return (0f, 0f);
            }
        }

        /// <summary>
        /// The group's effusivity, e = √(kρc) in J m⁻² K⁻¹ s^-½, how readily its material takes up heat and gives it
        /// back, or 0 for a group that stays steady state. One typical value per group: a value 30-40% off costs
        /// 15-90 NETD, against steady state's 194-596. Handbook values, to be checked against the standard tables
        /// before citing.
        /// </summary>
        public static double Effusivity(ThermalSurfaceGroup group)
        {
            switch (group)
            {
                // Masonry is brick walls and concrete roofs alike: the geometric mean of solid brick (k 0.7 W/m/K,
                // ρc 1.512 MJ/m³K: 1029) and concrete (1.4, 2.024: 1683). Brick then errs by 63 NETD, concrete 118.
                case ThermalSurfaceGroup.Object: return 1316.0;
                case ThermalSurfaceGroup.Paving: return 1260.0;      // asphalt, 0.75 and 2.116
                // Moist soil, 1.0 and 2.5; dry soil is about half. Grass and crops on the same soil.
                case ThermalSurfaceGroup.BareSoil:
                case ThermalSurfaceGroup.Grass:
                case ThermalSurfaceGroup.Crops: return 1581.0;
                default: return 0.0;
            }
        }
    }
}
