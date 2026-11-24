using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Profiling;
using UnityEngine;

namespace IMT.Thermal
{
    /// <summary>
    /// Records what every frame costs in Play mode, for a run to be measured against a frame budget. It sits beside a
    /// ThermalCapture and changes nothing in the scene; it turns VSync and the frame rate cap off for the run, so the
    /// frames run as fast as they can, and puts them back after.
    ///
    /// After <see cref="m_WarmUpFrames"/> it keeps, in memory, one row per frame on the main thread (the wall time since
    /// the last frame, the simulated instant, draw calls, batches, set-pass calls, triangles, memory) and one row per
    /// completed frame from FrameTimingManager (the CPU's frame, main and render threads, the wait for present, and
    /// the GPU's time). FrameTimingManager reports a frame a few frames after it ran, so the two lists are written
    /// separately rather than joined. Nothing touches the disk until the run ends: after <see cref="m_Frames"/> frames,
    /// or when Play stops. Then it writes, under <see cref="m_OutputDirectory"/>, run_&lt;local time&gt;_frames.csv,
    /// _gpu.csv and _info.json (the device, graphics API, target size, settings that change the cost), and logs one
    /// summary line against <see cref="m_BudgetMs"/>.
    /// </summary>
    [AddComponentMenu("Thermal/Thermal Frame Recorder")]
    public class ThermalFrameRecorder : MonoBehaviour
    {
        [Tooltip("Frames skipped after Play before recording starts: the start-up builds its tables and fills its " +
                 "history first.")]
        [SerializeField, Min(0)] int m_WarmUpFrames = 120;

        [Tooltip("Frames to record, then stop and write. 0 records until Play stops.")]
        [SerializeField, Min(0)] int m_Frames;

        [Tooltip("The frame budget the summary counts against, ms: 20 is real time at the camera's 50 Hz.")]
        [SerializeField, Min(0.1f)] float m_BudgetMs = 20f;

        [Tooltip("Turn VSync and the frame rate cap off for the run, so the frame time is the work, not the display.")]
        [SerializeField] bool m_Uncapped = true;

        [Tooltip("Folder for the run's files, relative to the project folder (in a player, to its data folder's " +
                 "parent).")]
        [SerializeField] string m_OutputDirectory = "Captures/timing";

        struct FrameRow
        {
            public int frame;
            public float wallMs;
            public DateTime simUtc;
            public long drawCalls, batches, setPass, triangles, systemMemory, gfxMemory, gcMemory;
        }

        struct GpuRow
        {
            public ulong start;
            public double cpuFrameMs, cpuMainMs, cpuRenderMs, presentWaitMs, gpuMs;
        }

        // FrameTimingManager keeps only the last few frames; read more than one per frame so none is missed when
        // the main thread runs ahead of the GPU.
        const int k_TimingsPerRead = 8;

        readonly List<FrameRow> m_FrameRows = new List<FrameRow>();
        readonly List<GpuRow> m_GpuRows = new List<GpuRow>();
        readonly FrameTiming[] m_Timings = new FrameTiming[k_TimingsPerRead];
        readonly List<FrameTiming> m_Fresh = new List<FrameTiming>(k_TimingsPerRead);
        ProfilerRecorder m_DrawCalls, m_Batches, m_SetPass, m_Triangles, m_SystemMemory, m_GfxMemory, m_GcMemory;
        ThermalEnvironment m_Environment;
        ThermalCapture m_Capture;
        ThermalFlight m_Flight;
        int m_SkipLeft, m_SavedVSync, m_SavedFrameRate;
        ulong m_LastStart;
        double m_LastRealtime;
        bool m_Recording, m_Written;
        string m_StartedLocal, m_Target;

        void OnEnable()
        {
            m_FrameRows.Clear();
            // Reserved up front, so the list does not grow (and copy itself) in the middle of the run.
            m_FrameRows.Capacity = m_Frames > 0 ? m_Frames : 1 << 16;
            m_GpuRows.Capacity = m_FrameRows.Capacity;
            m_GpuRows.Clear();
            m_LastStart = 0;
            m_Recording = false;
            m_Written = false;
            m_SkipLeft = m_WarmUpFrames;
            m_Environment = FindAnyObjectByType<ThermalEnvironment>();
            m_Capture = GetComponent<ThermalCapture>();
            if (m_Capture == null)
                m_Capture = FindAnyObjectByType<ThermalCapture>();
            m_Flight = FindAnyObjectByType<ThermalFlight>();

            m_DrawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            m_Batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
            m_SetPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            m_Triangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
            m_SystemMemory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "System Used Memory");
            m_GfxMemory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Gfx Used Memory");
            m_GcMemory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Used Memory");

            m_SavedVSync = QualitySettings.vSyncCount;
            m_SavedFrameRate = Application.targetFrameRate;
            if (m_Uncapped)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }

            foreach (string warning in Warnings())
                Debug.LogWarning("[Timing] " + warning);
        }

        void OnDisable()
        {
            if (m_Recording && !m_Written)
                Finish();
            m_DrawCalls.Dispose();
            m_Batches.Dispose();
            m_SetPass.Dispose();
            m_Triangles.Dispose();
            m_SystemMemory.Dispose();
            m_GfxMemory.Dispose();
            m_GcMemory.Dispose();
            if (m_Uncapped)
            {
                QualitySettings.vSyncCount = m_SavedVSync;
                Application.targetFrameRate = m_SavedFrameRate;
            }
        }

        void Update()
        {
            if (m_Written)
                return;
            FrameTimingManager.CaptureFrameTimings();
            if (m_SkipLeft > 0)
            {
                m_SkipLeft--;
                return;
            }
            if (!m_Recording)
            {
                m_Recording = true;
                m_StartedLocal = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                // Taken now: when Play stops the capture may release its target before this writes.
                RenderTexture target = m_Capture != null ? m_Capture.target : null;
                m_Target = target != null ? $"[{target.width},{target.height}]" : "null";
                // Timings of frames from before the start are not kept.
                uint n = FrameTimingManager.GetLatestTimings(k_TimingsPerRead, m_Timings);
                for (int i = 0; i < n; i++)
                    m_LastStart = Math.Max(m_LastStart, m_Timings[i].frameStartTimestamp);
                Debug.Log($"[Timing] recording from frame {Time.frameCount}" +
                          (m_Frames > 0 ? $" for {m_Frames} frames" : " until Play stops"));
                m_LastRealtime = Time.realtimeSinceStartupAsDouble;
                return;
            }

            // The real clock, not Time.unscaledDeltaTime: with Time.captureDeltaTime set (ThermalFlight) every frame's
            // delta is that step, however long the frame took.
            double now = Time.realtimeSinceStartupAsDouble;
            float wallMs = (float)((now - m_LastRealtime) * 1000.0);
            m_LastRealtime = now;
            m_FrameRows.Add(new FrameRow
            {
                frame = Time.frameCount,
                wallMs = wallMs,
                simUtc = m_Environment != null ? m_Environment.SunUtc : default,
                drawCalls = Last(m_DrawCalls),
                batches = Last(m_Batches),
                setPass = Last(m_SetPass),
                triangles = Last(m_Triangles),
                systemMemory = Last(m_SystemMemory),
                gfxMemory = Last(m_GfxMemory),
                gcMemory = Last(m_GcMemory),
            });
            ReadTimings();

            if (m_Frames > 0 && m_FrameRows.Count >= m_Frames)
                Finish();
        }

        static readonly Comparison<FrameTiming> s_ByStart =
            (a, b) => a.frameStartTimestamp.CompareTo(b.frameStartTimestamp);

        static long Last(ProfilerRecorder recorder) => recorder.Valid ? recorder.LastValue : -1;

        // Keeps every completed frame not kept yet, oldest first; a frame reported again is recognised by its start.
        void ReadTimings()
        {
            uint n = FrameTimingManager.GetLatestTimings(k_TimingsPerRead, m_Timings);
            if (n == 0)
                return;
            m_Fresh.Clear();
            for (int i = 0; i < n; i++)
                if (m_Timings[i].frameStartTimestamp > m_LastStart)
                    m_Fresh.Add(m_Timings[i]);
            m_Fresh.Sort(s_ByStart);
            foreach (FrameTiming t in m_Fresh)
            {
                m_GpuRows.Add(new GpuRow
                {
                    start = t.frameStartTimestamp,
                    cpuFrameMs = t.cpuFrameTime,
                    cpuMainMs = t.cpuMainThreadFrameTime,
                    cpuRenderMs = t.cpuRenderThreadFrameTime,
                    presentWaitMs = t.cpuMainThreadPresentWaitTime,
                    gpuMs = t.gpuFrameTime,
                });
                m_LastStart = t.frameStartTimestamp;
            }
        }

        IEnumerable<string> Warnings()
        {
            if (m_Capture == null)
                yield return "no Thermal Capture in the scene: the thermal target is not rendered";
            else
            {
                var settings = JsonUtility.ToJson(m_Capture);
                if (settings.Contains("\"m_WriteFrames\":true"))
                    yield return "Thermal Capture writes every frame to disk: the run measures the disk, turn Write " +
                                 "Frames off";
                if (settings.Contains("\"m_LogCentrePixel\":true"))
                    yield return "Thermal Capture logs the centre pixel every frame: a console line a frame costs " +
                                 "time in the editor, turn Log Centre Pixel off";
            }
            if (!FrameTimingManager.IsFeatureEnabled())
                yield return "frame timing statistics are off: the GPU's time is not recorded (Player settings, " +
                             "Frame Timing Stats)";
            if (Application.isEditor)
                yield return "in the editor the frame also pays for the editor (Scene view, Inspector, console): " +
                             "a player build gives the cost on its own";
        }

        void Finish()
        {
            m_Written = true;
            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", m_OutputDirectory));
            Directory.CreateDirectory(dir);
            string stem = Path.Combine(dir, "run_" + m_StartedLocal);

            var frames = new StringBuilder(
                "frame,wall_ms,sim_utc,draw_calls,batches,setpass_calls,triangles,system_mb,gfx_mb,gc_mb\n");
            foreach (FrameRow r in m_FrameRows)
                frames.Append(string.Format(CultureInfo.InvariantCulture,
                    "{0},{1:R},{2},{3},{4},{5},{6},{7},{8},{9}\n", r.frame, r.wallMs,
                    r.simUtc == default ? "" : r.simUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    r.drawCalls, r.batches, r.setPass, r.triangles, Mb(r.systemMemory), Mb(r.gfxMemory), Mb(r.gcMemory)));
            File.WriteAllText(stem + "_frames.csv", frames.ToString());

            double tick = FrameTimingManager.GetCpuTimerFrequency();
            ulong first = m_GpuRows.Count > 0 ? m_GpuRows[0].start : 0;
            var gpu = new StringBuilder("start_s,cpu_frame_ms,cpu_main_ms,cpu_render_ms,present_wait_ms,gpu_ms\n");
            foreach (GpuRow r in m_GpuRows)
                gpu.Append(string.Format(CultureInfo.InvariantCulture, "{0:R},{1:R},{2:R},{3:R},{4:R},{5:R}\n",
                    tick > 0 ? (r.start - first) / tick : 0, r.cpuFrameMs, r.cpuMainMs, r.cpuRenderMs,
                    r.presentWaitMs, r.gpuMs));
            File.WriteAllText(stem + "_gpu.csv", gpu.ToString());

            File.WriteAllText(stem + "_info.json", Info());

            var wall = new List<double>(m_FrameRows.Count);
            foreach (FrameRow r in m_FrameRows)
                wall.Add(r.wallMs);
            var gpuMs = new List<double>(m_GpuRows.Count);
            foreach (GpuRow r in m_GpuRows)
                if (r.gpuMs > 0)
                    gpuMs.Add(r.gpuMs);
            Debug.Log($"[Timing] {m_FrameRows.Count} frames: wall {Summary(wall)}; GPU " +
                      (gpuMs.Count > 0 ? Summary(gpuMs) : "not reported") + $". Written to {stem}_*.");
        }

        static string Mb(long bytes) =>
            bytes < 0 ? "" : (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture);

        // Mean, median, 95th and 99th percentile, worst, and the frames over the budget.
        string Summary(List<double> ms)
        {
            if (ms.Count == 0)
                return "no frames";
            var sorted = new List<double>(ms);
            sorted.Sort();
            double sum = 0;
            int over = 0;
            foreach (double v in sorted)
            {
                sum += v;
                if (v > m_BudgetMs)
                    over++;
            }
            double At(double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(q * (sorted.Count - 1) + 0.5))];
            return string.Format(CultureInfo.InvariantCulture,
                "mean {0:F2} ms, median {1:F2}, p95 {2:F2}, p99 {3:F2}, worst {4:F2}; {5} of {6} over {7:F0} ms",
                sum / sorted.Count, At(0.5), At(0.95), At(0.99), sorted[sorted.Count - 1], over, sorted.Count,
                m_BudgetMs);
        }

        string Info()
        {
            string Quote(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            var pairs = new List<string>
            {
                "\"started_local\":" + Quote(m_StartedLocal),
                "\"editor\":" + (Application.isEditor ? "true" : "false"),
                "\"unity\":" + Quote(Application.unityVersion),
                "\"scene\":" + Quote(gameObject.scene.name),
                "\"device\":" + Quote(SystemInfo.graphicsDeviceName),
                "\"graphics_api\":" + Quote(SystemInfo.graphicsDeviceType.ToString()),
                "\"driver\":" + Quote(SystemInfo.graphicsDeviceVersion),
                "\"cpu\":" + Quote(SystemInfo.processorType),
                "\"quality_level\":" + Quote(QualitySettings.names[QualitySettings.GetQualityLevel()]),
                "\"uncapped\":" + (m_Uncapped ? "true" : "false"),
                "\"budget_ms\":" + m_BudgetMs.ToString("R", CultureInfo.InvariantCulture),
                "\"warm_up_frames\":" + m_WarmUpFrames,
                "\"target\":" + (m_Target ?? "null"),
                "\"capture_settings\":" + (m_Capture != null ? JsonUtility.ToJson(m_Capture) : "null"),
                "\"flight\":" + (m_Flight != null ? m_Flight.Describe() : "null"),
                "\"frame_timing_stats\":" + (FrameTimingManager.IsFeatureEnabled() ? "true" : "false"),
                "\"async_readback\":" + (SystemInfo.supportsAsyncGPUReadback ? "true" : "false"),
                "\"sim_utc_first\":" + Quote(m_FrameRows.Count > 0 && m_FrameRows[0].simUtc != default
                    ? m_FrameRows[0].simUtc.ToString("o", CultureInfo.InvariantCulture) : ""),
                "\"sim_utc_last\":" + Quote(m_FrameRows.Count > 0 && m_FrameRows[m_FrameRows.Count - 1].simUtc != default
                    ? m_FrameRows[m_FrameRows.Count - 1].simUtc.ToString("o", CultureInfo.InvariantCulture) : ""),
            };
            return "{\n  " + string.Join(",\n  ", pairs) + "\n}\n";
        }
    }
}
