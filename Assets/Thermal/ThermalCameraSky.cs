using System;
using System.Threading.Tasks;
using UnityEngine;

namespace IMT.Thermal
{
    /// <summary>
    /// The camera's own sky (Thermal/Sky): per sub-band, the sky a camera at a height sees looking along a direction at
    /// or above the horizon, one ThermalMath.MarchSky to the top of the air each.
    /// <list type="bullet">
    /// <item>Over height: <see cref="Heights"/> heights every <see cref="HeightStep"/> m from the ground to
    /// ThermalMath.AtmosphereCeiling, read linearly between. The sky changes 0.2–0.47 NETD per metre the camera climbs,
    /// so a table at the camera's own height would have to be rebuilt every ~0.25 m; over height it is built when the
    /// air moves alone, and a moving camera reads it without lag. Every 50 m costs at most 0.06 NETD to 2950 m.</item>
    /// <item>By direction: <see cref="Rows"/> rows, sin(elevation) = w³, w even from 0 (the horizon) to 1 (the zenith),
    /// read linearly in w: 0.03 NETD (rows even in √(sin e) 0.05, in elevation 2).</item>
    /// </list>
    /// One RGBAFloat texture, <see cref="Rows"/> wide and <see cref="Heights"/> tall, the sub-bands in RGBA
    /// (ThermalMath.SubBandEdges' order). Below the horizon the read takes the horizon's row (a curved earth shows sky
    /// down to ~1° below the horizon from 900 m). Until the first table is taken - and with no atmosphere none is -
    /// Thermal/Sky draws the grey sky in its place (<see cref="Push"/>).
    /// </summary>
    public sealed class ThermalCameraSky : IDisposable
    {
        public const int Rows = 257, Heights = 61;
        public const double HeightStep = 50;   // m: Heights − 1 steps reach ThermalMath.AtmosphereCeiling

        // ThermalAtmosphere.hlsl's names; the Atmosphere Check binds its own tables by them too.
        public const string TableName = "_ThermalCameraSky", ParamsName = "_ThermalCameraSkyParams";

        static class Ids
        {
            public static readonly int Table = Shader.PropertyToID(TableName);
            public static readonly int Params = Shader.PropertyToID(ParamsName);
        }

        /// <summary>sin(elevation) of row <paramref name="r"/>: w³, w = r / (Rows − 1).</summary>
        public static double RowSine(int r)
        {
            double w = (double)r / (Rows - 1);
            return w * w * w;
        }

        /// <summary>The camera's height of row <paramref name="i"/> of heights, m above the ground.</summary>
        public static double HeightOf(int i) => i * HeightStep;

        /// <summary>The layout for the shader: x rows, y heights, z metres between heights, w 1: a table is bound.
        /// </summary>
        public static Vector4 Params => new Vector4(Rows, Heights, (float)HeightStep, 1);

        /// <summary>
        /// Fills <paramref name="table"/> ([(height * Rows + row) * 4 + sub-band], W/m²/sr), one MarchSky per height
        /// and row, in parallel when <paramref name="parallel"/>. Throws what MarchSky throws.
        /// </summary>
        public static void Build(ThermalAtmosphere atmosphere, AtmosphereAir air, Action<double, double[]> radiance,
                                 float[] table, bool parallel)
        {
            void Cell(int c)
            {
                var sky = new double[4];
                ThermalMath.MarchSky(atmosphere, air, HeightOf(c / Rows), RowSine(c % Rows), radiance, sky);
                for (int k = 0; k < 4; k++)
                    table[c * 4 + k] = (float)sky[k];
            }
            if (parallel)
            {
                try
                {
                    Parallel.For(0, Heights * Rows, ThermalGroundSky.BuildThreads, Cell);
                }
                catch (AggregateException e)
                {
                    throw e.Flatten().InnerExceptions[0];
                }
            }
            else
                for (int c = 0; c < Heights * Rows; c++)
                    Cell(c);
        }

        /// <summary>
        /// The table as the shader's CameraSkyAt (ThermalAtmosphere.hlsl) reads it, looking along a direction with
        /// <paramref name="sinElevation"/> from <paramref name="heightM"/>: w = ∛sin e (0 below the horizon) and the
        /// height, each clamped to the table, the four entries around them blended linearly. <paramref name="result"/>
        /// takes 4.
        /// </summary>
        public static void Lookup(float[] table, double sinElevation, double heightM, double[] result)
        {
            double x = Math.Cbrt(Math.Max(0, Math.Min(1, sinElevation))) * (Rows - 1);
            double y = Math.Max(0, Math.Min(Heights - 1, heightM / HeightStep));
            int c = Math.Min((int)Math.Floor(x), Rows - 2), r = Math.Min((int)Math.Floor(y), Heights - 2);
            double fc = x - c, fr = y - r;
            for (int k = 0; k < 4; k++)
            {
                double a = table[(r * Rows + c) * 4 + k], b = table[(r * Rows + c + 1) * 4 + k];
                double d = table[((r + 1) * Rows + c) * 4 + k], e = table[((r + 1) * Rows + c + 1) * 4 + k];
                double near = a + fc * (b - a), far = d + fc * (e - d);
                result[k] = near + fr * (far - near);
            }
        }

        /// <summary>Why a built table is not taken, or null: every entry finite and not negative.</summary>
        public static string Problem(float[] table)
        {
            for (int i = 0; i < table.Length; i++)
                if (!(table[i] >= 0) || float.IsInfinity(table[i]))
                {
                    int c = i / 4;
                    return $"the sky {table[i]} from {HeightOf(c / Rows):0} m at sin e {RowSine(c % Rows):0.######}, " +
                           $"sub-band {i % 4}";
                }
            return null;
        }

        const string k_NotWritten = "not written";

        Texture2D m_Table;
        readonly float[] m_TableData = new float[Heights * Rows * 4];
        Task<string> m_Build;
        AtmosphereAir m_Building, m_Started, m_Built;
        bool m_HasStarted, m_HasBuilt, m_NotWritten, m_Warned;

        /// <summary>True once a built table has been taken; until then the texture is 0.</summary>
        public bool HasTable => m_HasBuilt;

        /// <summary>What the table in the texture was built for (valid when <see cref="HasTable"/>).</summary>
        public AtmosphereAir BuiltAir => m_Built;

        /// <summary>True while ThermalMath.MarchSky throws NotImplementedException.</summary>
        public bool IsPlaceholder => m_NotWritten;

        public Texture2D Table => m_Table;

        /// <summary>
        /// Once per frame, on the main thread: takes a finished build into the texture, then starts the next if the air
        /// has moved since the last one began (ThermalGroundSky's steps). <paramref name="radiance"/> is called from
        /// worker threads.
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
            if (m_HasStarted && !ThermalGroundSky.Moved(m_Started, air))
                return;

            m_Started = m_Building = air;
            m_HasStarted = true;
            float[] table = m_TableData;
            m_Build = Task.Run(() =>
            {
                try
                {
                    Build(atmosphere, air, radiance, table, true);
                    return Problem(table);
                }
                catch (NotImplementedException)
                {
                    return k_NotWritten;
                }
                catch (Exception e)
                {
                    return $"MarchSky threw {e.GetType().Name} ({e.Message})";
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
                Debug.LogWarning("[Thermal] ThermalMath.MarchSky is not written yet, so Thermal/Sky draws the grey sky");
                return;
            }
            if (!m_Warned)
            {
                Debug.LogWarning($"[Thermal] the camera's sky table was not taken: {problem} - keeping the previous one " +
                                 "until the air moves again");
                m_Warned = true;
            }
        }

        /// <summary>
        /// Binds the texture and its layout as shader globals, the layout's w 0 until a built table is taken: until
        /// then SkyRadiance (ThermalCommon.hlsl) draws the grey sky.
        /// </summary>
        public void Push()
        {
            EnsureTexture();
            Vector4 layout = Params;
            layout.w = m_HasBuilt ? 1 : 0;
            Shader.SetGlobalTexture(Ids.Table, m_Table);
            Shader.SetGlobalVector(Ids.Params, layout);
        }

        void EnsureTexture()
        {
            if (m_Table != null)
                return;
            m_Table = new Texture2D(Rows, Heights, TextureFormat.RGBAFloat, false, true)
            {
                name = "ThermalCameraSky",
                // As the atmosphere's table: never saved, destroyed by Dispose, read with Load and blended in the
                // shader, never filtered by the hardware (whose 8-bit weights flickered the LUT).
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            m_Table.SetPixelData(new float[Heights * Rows * 4], 0);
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
