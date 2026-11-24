using System;
using System.Threading.Tasks;
using UnityEngine;

namespace IMT.Thermal
{
    /// <summary>
    /// The sky a surface reflects: per sub-band, R_k(N.y), what a Lambertian surface reflects of the sky above the
    /// horizon, by its normal's world y. Every surface is taken to stand on the ground.
    /// <list type="bullet">
    /// <item>The ground's sky: <see cref="Rows"/> directions, sin(elevation) = v², v even from 0 (the horizon) to 1 (the
    /// zenith), one ThermalMath.MarchSky each from the ground to the top of the air.</item>
    /// <item>The table: <see cref="Entries"/> values of N.y, even from −1 to 1, each ThermalMath.SkyReflected over the
    /// rows; one RGBAFloat texture, the sub-bands in RGBA (ThermalMath.SubBandEdges' order).</item>
    /// </list>
    /// For an emissivity 0.1 surface the rows and Simpson's rule cost 0.28 NETD, the table read linearly 0.10; the band
    /// model's own error is 0.2–2.7. The table depends on the air alone, not the camera: it is built off the main
    /// thread when the air has moved since the last build began, and swapped in whole. Until the first table is taken
    /// the texture is 0: surfaces reflect no sky above the horizon.
    /// </summary>
    public sealed class ThermalGroundSky : IDisposable
    {
        public const int Rows = 65, Entries = 256;
        public const double GroundHeight = 0;   // m: the height the sky is marched from

        // Each alone moves an emissivity 0.1 surface by ~0.02-0.05 NETD (~0.09 NETD per 0.01 K of air).
        const double k_AirStep = 0.002, k_DewStep = 0.001, k_OzoneStep = 0.1e-9, k_SummerStep = 0.001;

        // ThermalAtmosphere.hlsl's names; the Atmosphere Check binds its own tables by them too.
        public const string TableName = "_ThermalSkyReflected", ParamsName = "_ThermalSkyReflectedParams";

        static class Ids
        {
            public static readonly int Table = Shader.PropertyToID(TableName);
            public static readonly int Params = Shader.PropertyToID(ParamsName);
        }

        /// <summary>sin(elevation) of row <paramref name="r"/>: v², v = r / (Rows − 1).</summary>
        public static double RowSine(int r)
        {
            double v = (double)r / (Rows - 1);
            return v * v;
        }

        /// <summary>N.y of entry <paramref name="i"/>: −1 + 2 i / (Entries − 1).</summary>
        public static double EntryNormalY(int i) => -1.0 + 2.0 * i / (Entries - 1);

        /// <summary>
        /// Fills <paramref name="rows"/> ([row, sub-band], W/m²/sr), one MarchSky per row, the rows in parallel when
        /// <paramref name="parallel"/>; then <paramref name="table"/> ([entry, sub-band]), one SkyReflected per entry.
        /// Throws what they throw.
        /// </summary>
        public static void Build(ThermalAtmosphere atmosphere, AtmosphereAir air, Action<double, double[]> radiance,
                                 double[] rows, float[] table, bool parallel)
        {
            void Row(int r)
            {
                var sky = new double[4];
                ThermalMath.MarchSky(atmosphere, air, GroundHeight, RowSine(r), radiance, sky);
                for (int k = 0; k < 4; k++)
                    rows[r * 4 + k] = sky[k];
            }
            if (parallel)
            {
                try
                {
                    Parallel.For(0, Rows, BuildThreads, Row);
                }
                catch (AggregateException e)
                {
                    throw e.Flatten().InnerExceptions[0];
                }
            }
            else
                for (int r = 0; r < Rows; r++)
                    Row(r);

            var result = new double[4];
            for (int i = 0; i < Entries; i++)
            {
                ThermalMath.SkyReflected(rows, EntryNormalY(i), result);
                for (int k = 0; k < 4; k++)
                    table[i * 4 + k] = (float)result[k];
            }
        }

        /// <summary>
        /// The table at <paramref name="normalY"/> as the shader's SkyReflectedAt (ThermalAtmosphere.hlsl) reads it:
        /// the two entries around it, blended linearly; outside [−1, 1] the end entry. <paramref name="result"/> takes 4.
        /// </summary>
        public static void Lookup(float[] table, double normalY, double[] result)
        {
            double x = Math.Max(0, Math.Min(Entries - 1, (normalY + 1) * 0.5 * (Entries - 1)));
            int i = Math.Min((int)Math.Floor(x), Entries - 2);
            double f = x - i;
            for (int k = 0; k < 4; k++)
            {
                double a = table[i * 4 + k], b = table[(i + 1) * 4 + k];
                result[k] = a + f * (b - a);
            }
        }

        /// <summary>Why a built table is not taken, or null: every row and entry finite and not negative.</summary>
        public static string Problem(double[] rows, float[] table)
        {
            for (int i = 0; i < rows.Length; i++)
                if (!(rows[i] >= 0) || double.IsInfinity(rows[i]))
                    return $"the sky {rows[i]} at row {i / 4}, sub-band {i % 4}";
            for (int i = 0; i < table.Length; i++)
                if (!(table[i] >= 0) || float.IsInfinity(table[i]))
                    return $"R {table[i]} at N.y {EntryNormalY(i / 4):0.###}, sub-band {i % 4}";
            return null;
        }

        const string k_NotWritten = "not written";

        Texture2D m_Table;
        readonly double[] m_RowsData = new double[Rows * 4];
        readonly float[] m_TableData = new float[Entries * 4];
        Task<string> m_Build;
        AtmosphereAir m_Building, m_Started, m_Built;
        bool m_HasStarted, m_HasBuilt, m_NotWritten, m_Warned;

        /// <summary>True once a built table has been taken; until then the texture is 0.</summary>
        public bool HasTable => m_HasBuilt;

        /// <summary>What the table in the texture was built for (valid when <see cref="HasTable"/>).</summary>
        public AtmosphereAir BuiltAir => m_Built;

        /// <summary>True while ThermalMath.MarchSky or SkyReflected throws NotImplementedException.</summary>
        public bool IsPlaceholder => m_NotWritten;

        public Texture2D Table => m_Table;

        /// <summary>
        /// Once per frame, on the main thread: takes a finished build into the texture, then starts the next if the air
        /// has moved since the last one began. <paramref name="radiance"/> is called from worker threads.
        /// </summary>
        public void Update(ThermalAtmosphere atmosphere, AtmosphereAir air, Action<double, double[]> radiance)
        {
            EnsureTexture();
            if (m_Build != null)
            {
                if (!m_Build.IsCompleted)
                {
#if UNITY_EDITOR
                    if (!Application.isPlaying)
                        UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
#endif
                    return;
                }
                Finish();
            }
            if (atmosphere == null || !atmosphere.IsValid || !atmosphere.HasContinuum || m_NotWritten)
                return;
            if (m_HasStarted && !Moved(m_Started, air))
                return;

            m_Started = m_Building = air;
            m_HasStarted = true;
            double[] rows = m_RowsData;
            float[] table = m_TableData;
            m_Build = Task.Run(() =>
            {
                try
                {
                    Build(atmosphere, air, radiance, rows, table, true);
                    return Problem(rows, table);
                }
                catch (NotImplementedException)
                {
                    return k_NotWritten;
                }
                catch (Exception e)
                {
                    return $"MarchSky or SkyReflected threw {e.GetType().Name} ({e.Message})";
                }
            });
        }

        void Finish()
        {
            string problem = m_Build.Result;
            m_Build = null;
            if (problem == null)
            {
                m_Table.SetPixelData(m_TableData, 0);
                m_Table.Apply(false, false);
                m_Built = m_Building;
                m_HasBuilt = true;
                return;
            }
            if (problem == k_NotWritten)
            {
                m_NotWritten = true;
                Debug.LogWarning("[Thermal] ThermalMath.MarchSky or SkyReflected is not written yet, so the sky's " +
                                 "reflection table stays 0 (surfaces reflect no sky above the horizon)");
                return;
            }
            if (!m_Warned)
            {
                Debug.LogWarning($"[Thermal] the sky's reflection table was not taken: {problem} - keeping the previous " +
                                 "one until the air moves again");
                m_Warned = true;
            }
        }

        /// <summary>
        /// The threads each table build (this, ThermalCameraSky, ThermalAtmosphereTable) may use: a sixth of the logical
        /// processors, so the three builds that start together when the air moves leave half of them to Unity's main,
        /// render and job threads. Each cell is computed on its own, so the tables are the same however many run.
        /// </summary>
        internal static readonly ParallelOptions BuildThreads = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 6),
        };

        // Also the camera's sky's (ThermalCameraSky): there each step moves a sky pixel by ~0.05 NETD at most.
        internal static bool Moved(AtmosphereAir a, AtmosphereAir b)
        {
            return Math.Abs(a.airTemperatureK - b.airTemperatureK) >= k_AirStep ||
                   Math.Abs(a.dewPointK - b.dewPointK) >= k_DewStep ||
                   Math.Abs(a.ozone - b.ozone) >= k_OzoneStep ||
                   Math.Abs(a.summer - b.summer) >= k_SummerStep ||
                   a.altitudeM != b.altitudeM;
        }

        /// <summary>Binds the texture and its layout as shader globals.</summary>
        public void Push()
        {
            EnsureTexture();
            Shader.SetGlobalTexture(Ids.Table, m_Table);
            Shader.SetGlobalVector(Ids.Params, new Vector4(Entries, 0, 0, 0));
        }

        void EnsureTexture()
        {
            if (m_Table != null)
                return;
            m_Table = new Texture2D(Entries, 1, TextureFormat.RGBAFloat, false, true)
            {
                name = "ThermalSkyReflected",
                // As the atmosphere's table: never saved, destroyed by Dispose, read with Load and blended in the
                // shader, never filtered by the hardware (whose 8-bit weights flickered the LUT).
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            m_Table.SetPixelData(new float[Entries * 4], 0);
            m_Table.Apply(false, false);
            m_HasBuilt = m_HasStarted = false;
        }

        /// <summary>Waits for a build in flight, then frees the texture.</summary>
        public void Dispose()
        {
            try
            {
                m_Build?.Wait();
            }
            catch (AggregateException)
            {
            }
            m_Build = null;
            if (m_Table != null)
                UnityEngine.Object.DestroyImmediate(m_Table);
            m_Table = null;
            m_HasBuilt = m_HasStarted = false;
        }
    }
}
