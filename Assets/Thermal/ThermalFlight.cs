using System.Collections.Generic;
using System.Globalization;
using ProceduralGeneration;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace IMT.Thermal
{
    /// <summary>
    /// Flies the object it sits on (the thermal camera) over the generated terrain in Play mode, the same flight every
    /// run: for a ThermalFrameRecorder to time, and for the CV tests' frames. The route follows the focus the terrain's
    /// detail was built around (the TerrainConfig's mode): in Radius mode a circle round the config's centre, in Path
    /// mode the config's path, a centripetal Catmull-Rom curve through its nodes. The camera keeps one altitude,
    /// <see cref="m_Height"/> above the ground under the route's start, flies at a constant ground speed, and looks
    /// along the route and down by <see cref="m_Pitch"/>.
    ///
    /// Every frame advances simulated time by exactly 1 / <see cref="m_FrameRate"/> (Time.captureDeltaTime), however
    /// long it took to render: frame n shows the same view in every run, and ThermalEnvironment's clock moves with the
    /// flight. At the end of the route Play stops, so a recorder writes its run.
    ///
    /// Settings are in ground metres. The terrain's world is Web Mercator metres times the config's scale, converted
    /// with TerrainConfig.GetMeterScale. The ground comes from the terrain renderers' bounds, since the chunks carry no
    /// colliders: under a point, the lowest bottom of the renderers whose bounds contain it.
    /// </summary>
    [DefaultExecutionOrder(-200)]
    [AddComponentMenu("Thermal/Thermal Flight")]
    public class ThermalFlight : MonoBehaviour
    {
        [Tooltip("The terrain to fly over. Empty: the first TerrainCoordinator in the scene.")]
        [SerializeField] TerrainCoordinator m_Terrain;

        [Tooltip("Altitude above the ground under the route's start, metres, kept for the whole flight.")]
        [SerializeField, Min(1f)] float m_Height = 200f;

        [Tooltip("Ground speed, metres per second.")]
        [SerializeField, Min(0.1f)] float m_Speed = 30f;

        [Tooltip("How far below the horizon the camera looks, degrees.")]
        [SerializeField, Range(0f, 90f)] float m_Pitch = 25f;

        [Tooltip("Radius mode: the circle's radius round the terrain config's centre, metres. Keep it well inside the " +
                 "config's radius, where the detail is finest.")]
        [SerializeField, Min(1f)] float m_CircleRadius = 1500f;

        [Tooltip("Radius mode: times round the circle.")]
        [SerializeField, Min(0.01f)] float m_Laps = 1f;

        [Tooltip("Simulated time per frame is 1 / this, Hz: the camera's 50 Hz.")]
        [SerializeField, Min(1f)] float m_FrameRate = 50f;

        [Tooltip("Stop Play at the end of the route, so a recorder writes its run. Off: the camera holds its last pose.")]
        [SerializeField] bool m_StopAtEnd = true;

        // Path mode samples its curve about this often, ground metres, for the arc-length table.
        const float k_TableStepMetres = 2f;
        // The route is checked for terrain under it this often, ground metres.
        const float k_SurveyStepMetres = 50f;

        // The route is worked out in double precision: in float, a straight route's heading wobbles by hundredths of a
        // degree from frame to frame, a few pixels of false motion at 2560 wide.
        TerrainCoordinator m_Coordinator;
        Bounds[] m_TerrainBounds;
        bool m_Circle;
        double m_MetreScale;    // world units per ground metre
        double m_LengthUnits;   // the route's length, world units
        float m_Altitude;       // world y of the flight
        // Circle: centre and radius on the horizontal plane, world (x, z).
        DoubleVector2 m_Centre;
        double m_RadiusUnits;
        // Path: the nodes on the horizontal plane, world (x, z), and the arc-length table, distance along the curve
        // (world units) against the curve's parameter (node index plus the fraction to the next node).
        readonly List<DoubleVector2> m_Nodes = new List<DoubleVector2>();
        readonly List<double> m_TableDistance = new List<double>();
        readonly List<double> m_TableParameter = new List<double>();
        // From the survey: ground under the start (lowest and highest of the renderers there), the range of the
        // ground along the route, the share of the route with no terrain under it, and the tightest turn (deg/s).
        float m_StartGround, m_StartGroundTop, m_RouteGroundLow, m_RouteGroundHigh, m_Uncovered, m_TightestTurn;

        long m_Frame;
        bool m_Flying;
        float m_SavedCaptureDelta;

        void OnEnable()
        {
            if (!Application.isPlaying)
                return;
            if (!Build(true, out string problem))
            {
                Debug.LogWarning("[Flight] not flying: " + problem, this);
                return;
            }
            m_SavedCaptureDelta = Time.captureDeltaTime;
            Time.captureDeltaTime = 1f / m_FrameRate;
            m_Frame = 0;
            m_Flying = true;
            Place(0.0);
            Debug.Log("[Flight] " + Summary(), this);
            if (m_Uncovered > 0f)
                Debug.LogWarning($"[Flight] {100f * m_Uncovered:F0}% of the route has no terrain under it", this);
        }

        void OnDisable()
        {
            if (m_Flying)
                Stop();
        }

        void Update()
        {
            if (!m_Flying)
                return;
            m_Frame++;
            double s = m_Frame * (double)m_Speed / m_FrameRate * m_MetreScale;
            if (s >= m_LengthUnits)
            {
                Place(m_LengthUnits);
                Finish();
                return;
            }
            Place(s);
        }

        void Place(double s)
        {
            DoubleVector2 p = Position(s), d = Direction(s);
            transform.SetPositionAndRotation(new Vector3((float)p.x, m_Altitude, (float)p.y),
                Quaternion.LookRotation(new Vector3((float)d.x, 0f, (float)d.y), Vector3.up) *
                Quaternion.Euler(m_Pitch, 0f, 0f));
        }

        void Stop()
        {
            m_Flying = false;
            Time.captureDeltaTime = m_SavedCaptureDelta;
        }

        void Finish()
        {
            Stop();
            Debug.Log($"[Flight] end of the route: {m_Frame} frames, {m_Frame / m_FrameRate:F1} s simulated", this);
            if (!m_StopAtEnd)
                return;
#if UNITY_EDITOR
            EditorApplication.ExitPlaymode();
#else
            Application.Quit();
#endif
        }

        // ------------------------------------------------------------------ route

        bool Build(bool survey, out string problem)
        {
            problem = null;
            m_Coordinator = m_Terrain != null ? m_Terrain : FindAnyObjectByType<TerrainCoordinator>();
            TerrainConfig config = m_Coordinator != null ? m_Coordinator.terrainConfig : null;
            if (config == null)
            {
                problem = m_Coordinator == null ? "no TerrainCoordinator in the scene"
                                                : "the TerrainCoordinator has no terrain config";
                return false;
            }
            MeshRenderer[] renderers = m_Coordinator.GetComponentsInChildren<MeshRenderer>();
            m_TerrainBounds = new Bounds[renderers.Length];
            for (int i = 0; i < renderers.Length; i++)
                m_TerrainBounds[i] = renderers[i].bounds;

            m_MetreScale = config.GetMeterScale();
            m_Circle = config.mode == FlightPreviewMode.Radius;
            if (m_Circle)
            {
                m_Centre = ToWorld(config, config.center);
                m_RadiusUnits = m_CircleRadius * m_MetreScale;
                m_LengthUnits = 2.0 * System.Math.PI * m_RadiusUnits * m_Laps;
            }
            else
            {
                m_Nodes.Clear();
                foreach (DoubleVector2 node in config.path)
                {
                    DoubleVector2 p = ToWorld(config, node);
                    if (m_Nodes.Count == 0 || Distance(p, m_Nodes[m_Nodes.Count - 1]) > 0.0)
                        m_Nodes.Add(p);
                }
                if (m_Nodes.Count < 2)
                {
                    problem = "the terrain config is in Path mode, and its path has fewer than two distinct nodes";
                    return false;
                }
                BuildTable();
            }

            m_StartGround = GroundUnder(Position(0.0), out m_StartGroundTop);
            if (float.IsNaN(m_StartGround))
            {
                problem = "no terrain under the route's start: generate the terrain first";
                return false;
            }
            m_Altitude = (float)(m_StartGround + m_Height * m_MetreScale);
            if (survey)
                Survey();
            return true;
        }

        DoubleVector2 ToWorld(TerrainConfig config, DoubleVector2 mercator)
        {
            DoubleVector2 local = config.MercatorToWorld(mercator);
            Vector3 world = m_Coordinator.transform.TransformPoint(new Vector3((float)local.x, 0f, (float)local.y));
            return new DoubleVector2(world.x, world.z);
        }

        static double Distance(DoubleVector2 a, DoubleVector2 b)
        {
            double dx = a.x - b.x, dy = a.y - b.y;
            return System.Math.Sqrt(dx * dx + dy * dy);
        }

        void BuildTable()
        {
            m_TableDistance.Clear();
            m_TableParameter.Clear();
            m_TableDistance.Add(0.0);
            m_TableParameter.Add(0.0);
            double step = k_TableStepMetres * m_MetreScale;
            double length = 0.0;
            DoubleVector2 previous = m_Nodes[0];
            for (int i = 0; i + 1 < m_Nodes.Count; i++)
            {
                int samples = (int)System.Math.Clamp(System.Math.Ceiling(Distance(m_Nodes[i], m_Nodes[i + 1]) / step),
                                                     8.0, 100000.0);
                for (int k = 1; k <= samples; k++)
                {
                    double t = i + (double)k / samples;
                    DoubleVector2 p = Curve(t);
                    double d = Distance(previous, p);
                    if (d <= 0.0)
                        continue;
                    length += d;
                    previous = p;
                    m_TableDistance.Add(length);
                    m_TableParameter.Add(t);
                }
            }
            m_LengthUnits = length;
        }

        /// <summary>The route's point at <paramref name="s"/> world units from its start, world (x, z).</summary>
        DoubleVector2 Position(double s)
        {
            if (m_Circle)
            {
                double a = s / m_RadiusUnits;
                return m_Centre + m_RadiusUnits * new DoubleVector2(System.Math.Cos(a), System.Math.Sin(a));
            }
            return Curve(Parameter(s));
        }

        /// <summary>The route's unit direction of travel at <paramref name="s"/>, world (x, z).</summary>
        DoubleVector2 Direction(double s)
        {
            if (m_Circle)
            {
                double a = s / m_RadiusUnits;
                return new DoubleVector2(-System.Math.Sin(a), System.Math.Cos(a));
            }
            double h = 0.5 * m_MetreScale;
            DoubleVector2 v = Position(System.Math.Min(s + h, m_LengthUnits)) - Position(System.Math.Max(s - h, 0.0));
            return v / Distance(v, DoubleVector2.zero);
        }

        double Parameter(double s)
        {
            int i = m_TableDistance.BinarySearch(s);
            if (i >= 0)
                return m_TableParameter[i];
            i = ~i;
            if (i == 0)
                return 0.0;
            if (i >= m_TableDistance.Count)
                return m_TableParameter[m_TableParameter.Count - 1];
            double f = (s - m_TableDistance[i - 1]) / (m_TableDistance[i] - m_TableDistance[i - 1]);
            return m_TableParameter[i - 1] + f * (m_TableParameter[i] - m_TableParameter[i - 1]);
        }

        /// <summary>
        /// The path's centripetal Catmull-Rom curve at parameter <paramref name="t"/>: node i at t = i. The ends get a
        /// mirrored node, so the curve runs straight into the first and last node.
        /// </summary>
        DoubleVector2 Curve(double t)
        {
            int n = m_Nodes.Count;
            int i = System.Math.Clamp((int)t, 0, n - 2);
            double u = System.Math.Clamp(t - i, 0.0, 1.0);
            DoubleVector2 p1 = m_Nodes[i], p2 = m_Nodes[i + 1];
            DoubleVector2 p0 = i > 0 ? m_Nodes[i - 1] : 2.0 * p1 - p2;
            DoubleVector2 p3 = i + 2 < n ? m_Nodes[i + 2] : 2.0 * p2 - p1;
            // Knots spaced by the square root of the chord (centripetal), evaluated by Barry and Goldman's pyramid.
            double t0 = 0.0;
            double t1 = t0 + System.Math.Sqrt(Distance(p0, p1));
            double t2 = t1 + System.Math.Sqrt(Distance(p1, p2));
            double t3 = t2 + System.Math.Sqrt(Distance(p2, p3));
            double k = t1 + u * (t2 - t1);
            DoubleVector2 a1 = Mix(p0, p1, t0, t1, k), a2 = Mix(p1, p2, t1, t2, k), a3 = Mix(p2, p3, t2, t3, k);
            DoubleVector2 b1 = Mix(a1, a2, t0, t2, k), b2 = Mix(a2, a3, t1, t3, k);
            return Mix(b1, b2, t1, t2, k);
        }

        static DoubleVector2 Mix(DoubleVector2 a, DoubleVector2 b, double ta, double tb, double t) =>
            tb - ta <= 0.0 ? a : ((tb - t) * a + (t - ta) * b) / (tb - ta);

        // ------------------------------------------------------------------ ground

        /// <summary>
        /// The lowest bottom of the terrain renderers whose bounds contain <paramref name="xz"/>, and that renderer's
        /// top in <paramref name="top"/>; NaN for both where there is none.
        /// </summary>
        float GroundUnder(DoubleVector2 xz, out float top)
        {
            float lowest = float.NaN;
            top = float.NaN;
            foreach (Bounds b in m_TerrainBounds)
            {
                if (xz.x < b.min.x || xz.x > b.max.x || xz.y < b.min.z || xz.y > b.max.z)
                    continue;
                if (float.IsNaN(lowest) || b.min.y < lowest)
                {
                    lowest = b.min.y;
                    top = b.max.y;
                }
            }
            return lowest;
        }

        void Survey()
        {
            int samples = System.Math.Max(2, (int)System.Math.Ceiling(m_LengthUnits / (k_SurveyStepMetres * m_MetreScale)) + 1);
            double secondsPerSample = m_LengthUnits / m_MetreScale / (samples - 1) / m_Speed;
            int bare = 0;
            m_RouteGroundLow = float.PositiveInfinity;
            m_RouteGroundHigh = float.NegativeInfinity;
            m_TightestTurn = 0f;
            DoubleVector2 previous = default;
            for (int i = 0; i < samples; i++)
            {
                double s = m_LengthUnits * i / (samples - 1);
                DoubleVector2 d = Direction(s);
                if (i > 0)
                {
                    double cos = System.Math.Clamp(d.x * previous.x + d.y * previous.y, -1.0, 1.0);
                    m_TightestTurn = System.Math.Max(m_TightestTurn,
                        (float)(System.Math.Acos(cos) * 180.0 / System.Math.PI / secondsPerSample));
                }
                previous = d;
                float g = GroundUnder(Position(s), out _);
                if (float.IsNaN(g))
                {
                    bare++;
                    continue;
                }
                m_RouteGroundLow = Mathf.Min(m_RouteGroundLow, g);
                m_RouteGroundHigh = Mathf.Max(m_RouteGroundHigh, g);
            }
            m_Uncovered = (float)bare / samples;
        }

        // ------------------------------------------------------------------ reporting

        float RouteMetres => m_MetreScale > 0.0 ? (float)(m_LengthUnits / m_MetreScale) : 0f;

        string Summary()
        {
            float seconds = RouteMetres / m_Speed;
            string route = m_Circle
                ? $"{m_Laps:0.##} lap(s) of a {m_CircleRadius / 1000f:0.###} km radius circle round the terrain's centre"
                : $"the terrain's path through {m_Nodes.Count} nodes";
            return $"{route}: {RouteMetres / 1000f:F2} km at {m_Speed:0.#} m/s, {seconds:F0} s simulated, " +
                   $"{Mathf.CeilToInt(seconds * m_FrameRate)} frames at {m_FrameRate:0.#} Hz; {m_Height:0.#} m above the " +
                   $"ground under the start (the terrain there spans {(m_StartGroundTop - m_StartGround) / m_MetreScale:F0} " +
                   $"m), looking {m_Pitch:0.#}° down, turning at most {m_TightestTurn:0.#}°/s; the ground along the route lies " +
                   $"{(m_RouteGroundLow - m_StartGround) / m_MetreScale:+0;-0} to " +
                   $"{(m_RouteGroundHigh - m_StartGround) / m_MetreScale:+0;-0} m from the start's " +
                   $"({m_MetreScale:F3} world units a metre)";
        }

        /// <summary>The flight's settings and route as a JSON object, for a recorder's run info.</summary>
        public string Describe()
        {
            // The closing brace is added outside the format: "{9:R}}}" reads the escaped brace into the specifier.
            return string.Format(CultureInfo.InvariantCulture,
                "{{\"route\":\"{0}\",\"height_m\":{1:R},\"speed_m_s\":{2:R},\"pitch_deg\":{3:R},\"circle_radius_m\":{4}," +
                "\"laps\":{5},\"frame_rate_hz\":{6:R},\"route_m\":{7:R},\"units_per_metre\":{8:R},\"altitude_y\":{9:R}",
                m_MetreScale <= 0.0 ? "none" : m_Circle ? "circle" : "path", m_Height, m_Speed, m_Pitch,
                m_Circle ? m_CircleRadius.ToString("R", CultureInfo.InvariantCulture) : "null",
                m_Circle ? m_Laps.ToString("R", CultureInfo.InvariantCulture) : "null",
                m_FrameRate, RouteMetres, m_MetreScale, m_Altitude) + "}";
        }

        void OnDrawGizmosSelected()
        {
            // Without the survey: the gizmo is drawn on every repaint while selected.
            if (!m_Flying && !Build(false, out _))
                return;
            Gizmos.color = Color.cyan;
            const int segments = 256;
            Vector3 previous = default;
            for (int i = 0; i <= segments; i++)
            {
                DoubleVector2 p = Position(m_LengthUnits * i / segments);
                var point = new Vector3((float)p.x, m_Altitude, (float)p.y);
                if (i > 0)
                    Gizmos.DrawLine(previous, point);
                previous = point;
            }
        }
    }
}
