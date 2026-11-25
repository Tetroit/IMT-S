using System.Globalization;
using System.IO;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;


namespace IMT.Thermal
{
    /// <summary>
    /// Skeleton capture path: render to a single-channel float target, and, when frames are written or the centre
    /// pixel logged, read it back. No physics here - this only proves the plumbing preserves values.
    ///
    /// Frames are written as little-endian float32, row-major, origin bottom-left, with a sidecar
    /// .json naming the dimensions. Raw rather than PNG or EXR because the consumer is numpy, and
    /// because any image encoder is another place values could be silently transformed.
    /// Each frame also gets its own frame_N.json: the camera's pose and projection, the inputs the tables in use were
    /// built for, the simulated instant and Unity's frame number, so a capture can be predicted pixel by pixel. They
    /// are taken as the camera begins rendering a frame; the readback the next LateUpdate requests reads that frame
    /// (it is queued before the next frame renders), and the two are written together. Pixels and pose are the same
    /// frame's with a moving camera too. Frame 0 is the first frame the camera rendered.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    [AddComponentMenu("Thermal/Thermal Capture")]
    public class ThermalCapture : MonoBehaviour
    {
        [Header("Target")]
        [SerializeField] int m_Width = 640;
        [SerializeField] int m_Height = 512;

        [Header("Capture")]
        [SerializeField] bool m_WriteFrames;
        [SerializeField] string m_OutputDirectory = "Captures";

        [Header("Verification")]
        [Tooltip("Log the centre pixel each frame. Use this to confirm a known constant survives.")]
        [SerializeField] bool m_LogCentrePixel = true;

        Camera m_Camera;
        ThermalEnvironment m_Environment;
        RenderTexture m_Target;
        float[] m_Pixels;
        bool m_ReadbackPending;
        int m_FrameIndex;
        // Whether the camera has rendered into the target since enable, and, when frames are written, the sidecar of
        // the frame it rendered last.
        bool m_Rendered;
        string m_RenderedSidecar;

        /// <summary>The float target the camera renders into.</summary>
        public RenderTexture target { get { return m_Target; } }

        void OnEnable()
        {
            m_Camera = GetComponent<Camera>();
            m_Environment = FindAnyObjectByType<ThermalEnvironment>();

            m_Target = new RenderTexture(m_Width, m_Height, 24, RenderTextureFormat.RFloat,
                                         RenderTextureReadWrite.Linear)
            {
                name = "ThermalTarget",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            m_Target.Create();

            m_Camera.targetTexture = m_Target;

            // Post-processing would tonemap and colour-convert the values. There is no display
            // here; the buffer is a measurement.
            var data = m_Camera.GetUniversalAdditionalCameraData();
            if (data != null)
                data.renderPostProcessing = false;

            m_FrameIndex = 0;
            m_Rendered = false;
            m_RenderedSidecar = null;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        }

        void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;

            if (m_Camera != null)
                m_Camera.targetTexture = null;

            if (m_Target != null)
            {
                m_Target.Release();
                if (Application.isPlaying) Destroy(m_Target); else DestroyImmediate(m_Target);
                m_Target = null;
            }
        }

        void LateUpdate()
        {
            // The readback copies the whole target off the GPU (20 MB at 2560×2048) and into an array on the main
            // thread; only writing frames and logging the centre pixel use it, so without either it is skipped.
            if (!m_WriteFrames && !m_LogCentrePixel)
                return;
            if (!m_Rendered || m_Target == null || m_ReadbackPending || !SystemInfo.supportsAsyncGPUReadback)
                return;

            m_ReadbackPending = true;
            int index = m_FrameIndex++;
            string sidecar = m_WriteFrames ? m_RenderedSidecar : null;

            AsyncGPUReadback.Request(m_Target, 0, TextureFormat.RFloat, request =>
            {
                m_ReadbackPending = false;
                if (request.hasError)
                {
                    Debug.LogError("[Thermal] readback failed");
                    return;
                }

                NativeArray<float> data = request.GetData<float>();
                if (m_Pixels == null || m_Pixels.Length != data.Length)
                    m_Pixels = new float[data.Length];
                data.CopyTo(m_Pixels);

                OnFrame(index, sidecar);
            });
        }

        void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (camera != m_Camera)
                return;
            m_Rendered = true;
            m_RenderedSidecar = m_WriteFrames ? Sidecar() : null;
        }

        void OnFrame(int index, string sidecar)
        {
            if (m_LogCentrePixel)
            {
                int centre = (m_Height / 2) * m_Width + (m_Width / 2);
                Debug.Log(string.Format("[Thermal] frame {0}  centre = {1:R}", index, m_Pixels[centre]));
            }
            
            if (m_WriteFrames)
                WriteFrame(index, sidecar);
        }

        void WriteFrame(int index, string sidecar)
        {
            string dir = Path.Combine(Application.dataPath, "..", m_OutputDirectory);
            Directory.CreateDirectory(dir);

            if (index == 0)
            {
                File.WriteAllText(Path.Combine(dir, "meta.json"),
                    string.Format("{{\"width\":{0},\"height\":{1},\"dtype\":\"float32\",\"origin\":\"bottom-left\"}}",
                                  m_Width, m_Height));
            }

            var bytes = new byte[m_Pixels.Length * sizeof(float)];
            System.Buffer.BlockCopy(m_Pixels, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(Path.Combine(dir, string.Format("frame_{0:D6}.raw", index)), bytes);
            if (sidecar != null)
                File.WriteAllText(Path.Combine(dir, string.Format("frame_{0:D6}.json", index)), sidecar);
        }

        string Sidecar()
        {
            Transform t = m_Camera.transform;
            Vector3 p = t.position;
            Quaternion q = t.rotation;
            // The closing braces are added outside the format: "{10:R}}}" reads the escaped brace into the specifier.
            string camera = string.Format(CultureInfo.InvariantCulture,
                "\"camera\":{{\"position\":[{0:R},{1:R},{2:R}],\"rotation\":[{3:R},{4:R},{5:R},{6:R}],\"fov\":{7:R}," +
                "\"aspect\":{8:R},\"near\":{9:R},\"far\":{10:R}", p.x, p.y, p.z, q.x, q.y, q.z, q.w,
                m_Camera.fieldOfView, m_Camera.aspect, m_Camera.nearClipPlane, m_Camera.farClipPlane) + "}";
            ThermalAtmosphereTable table = m_Environment != null ? m_Environment.AtmosphereTable : null;
            string atmosphere = "null";
            if (table != null && table.HasTable)
            {
                ThermalAtmosphereTable.Inputs i = table.BuiltInputs;
                atmosphere = string.Format(CultureInfo.InvariantCulture,
                    "{{\"air_K\":{0:R},\"dew_point_K\":{1:R},\"altitude_m\":{2:R},\"ozone\":{3:R},\"summer\":{4:R}," +
                    "\"camera_height_m\":{5:R},\"far_m\":{6:R}", i.air.airTemperatureK, i.air.dewPointK,
                    i.air.altitudeM, i.air.ozone, i.air.summer, i.cameraHeightM, i.farM) + "}";
            }
            // The sky a surface reflects: the air its table was built for; null until one is.
            ThermalGroundSky sky = m_Environment != null ? m_Environment.GroundSky : null;
            string reflected = "null";
            if (sky != null && sky.HasTable)
            {
                AtmosphereAir a = sky.BuiltAir;
                reflected = string.Format(CultureInfo.InvariantCulture,
                    "{{\"air_K\":{0:R},\"dew_point_K\":{1:R},\"altitude_m\":{2:R},\"ozone\":{3:R},\"summer\":{4:R}",
                    a.airTemperatureK, a.dewPointK, a.altitudeM, a.ozone, a.summer) + "}";
            }
            // The camera's own sky (Thermal/Sky): the air its table was built for; null until one is.
            ThermalCameraSky cameraSky = m_Environment != null ? m_Environment.CameraSky : null;
            string seen = "null";
            if (cameraSky != null && cameraSky.HasTable)
            {
                AtmosphereAir a = cameraSky.BuiltAir;
                seen = string.Format(CultureInfo.InvariantCulture,
                    "{{\"air_K\":{0:R},\"dew_point_K\":{1:R},\"altitude_m\":{2:R},\"ozone\":{3:R},\"summer\":{4:R}",
                    a.airTemperatureK, a.dewPointK, a.altitudeM, a.ozone, a.summer) + "}";
            }
            string instant = m_Environment != null
                ? "\"" + m_Environment.SunUtc.ToString("o", CultureInfo.InvariantCulture) + "\"" : "null";
            return "{\"unity_frame\":" + Time.frameCount + ",\"sim_utc\":" + instant + "," + camera +
                   ",\"atmosphere_table\":" + atmosphere + ",\"sky_reflected\":" + reflected + ",\"camera_sky\":" +
                   seen + "}";
        }
    }
}
