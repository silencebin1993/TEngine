using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 3 层低开销视差穿云云幕与满遮原子换景协调器（0 新增贴图显存、T0/T1/T4 零 DrawCall）。
    /// 支持无头模式（parent == null）：纯数学状态机可直接被 EditMode 自检驱动。
    /// 高度曲线：
    /// - 0..220m:   opacity = 0（地面/高空清晰可见）
    /// - 220..340m: 平滑升至 1.0（上行入云）
    /// - 340..560m: 满遮窗 opacity = 1.0（>= 0.98，在 420m 上行 / 410m 下行完成原子换景）
    /// - 560..720m: 平滑淡出至 0.0（出云见 3D 星球球体）
    /// </summary>
    public sealed class PlanetCloudVeilTransition : IDisposable
    {
        public const string CloudVeilShaderName = "BinGames/Terrain/PlanetCloudVeilV6";

        private const float FadeInStartM = 220f;
        private const float OpaqueStartM = 340f;
        private const float OpaqueEndM = 560f;
        private const float FadeOutEndM = 720f;
        private const float SwitchToOrbitAglM = 420f;
        private const float SwitchToGroundAglM = 410f;
        private const float DescentPrewarmAglM = 600f;
        private const float OpaqueThreshold = 0.98f;
        private const int LayerCount = 3;

        private static readonly int PropVeilOpacity = Shader.PropertyToID("_VeilOpacity");
        private static readonly int PropLayerDensity = Shader.PropertyToID("_LayerDensity");
        private static readonly int PropLayerScrollScale = Shader.PropertyToID("_LayerScrollScale");
        private static readonly int PropLayerScrollSpeed = Shader.PropertyToID("_LayerScrollSpeed");
        private static readonly int PropDayFactor = Shader.PropertyToID("_DayFactor");
        private static readonly int PropEdgeFadeStart = Shader.PropertyToID("_EdgeFadeStart");
        private static readonly int PropSolidFillLock = Shader.PropertyToID("_SolidFillLock");

        private static readonly float[] LayerHeights = { 260f, 390f, 560f };
        private static readonly float[] LayerRadii = { 950f, 1250f, 1550f };
        private static readonly float[] LayerDensities = { 0.68f, 1.00f, 0.72f };
        private static readonly float[] LayerScales = { 0.0022f, 0.0031f, 0.0017f };
        private static readonly float[] LayerSpeeds = { 0.012f, 0.008f, 0.005f };

        private readonly GameObject _rootGo;
        private readonly GameObject[] _layerGos;
        private readonly Material[] _layerMats;
        private readonly Mesh _discMesh;
        private readonly bool _hasVisuals;

        private float _cloudVeilOpacity;
        private bool _isInOrbitSpace;
        private bool _isVisible;
        private bool _descentPrewarmFired;
        private bool _disposed;

        public float CloudVeilOpacity => _cloudVeilOpacity;
        public bool IsInOrbitSpace => _isInOrbitSpace;
        public bool IsVisible => _isVisible;
        public int SwitchToOrbitCount { get; private set; }
        public int SwitchToGroundCount { get; private set; }
        public int DescentPrewarmCount { get; private set; }

        public event Action<bool> OnOpaqueCloudSwitch;
        public event Action<Vector2> OnDescentPrewarmRequested;

        public PlanetCloudVeilTransition(Transform parent = null)
        {
            if (parent == null)
            {
                _hasVisuals = false;
                return;
            }

            Shader shader = Shader.Find(CloudVeilShaderName);
            if (shader == null)
            {
                _hasVisuals = false;
                return;
            }

            _hasVisuals = true;
            _rootGo = new GameObject("TerrainV6_CloudVeilTransition")
            {
                hideFlags = HideFlags.DontSave
            };
            _rootGo.transform.SetParent(parent, false);
            _discMesh = BuildDiscMesh(32);

            _layerGos = new GameObject[LayerCount];
            _layerMats = new Material[LayerCount];

            for (int i = 0; i < LayerCount; i++)
            {
                GameObject go = new GameObject($"CloudVeil_Layer{i}")
                {
                    hideFlags = HideFlags.DontSave
                };
                go.transform.SetParent(_rootGo.transform, false);
                go.transform.localScale = new Vector3(LayerRadii[i], 1f, LayerRadii[i]);

                MeshFilter mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = _discMesh;

                MeshRenderer mr = go.AddComponent<MeshRenderer>();
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.lightProbeUsage = LightProbeUsage.Off;
                mr.reflectionProbeUsage = ReflectionProbeUsage.Off;

                Material mat = new Material(shader)
                {
                    name = $"CloudVeil_LayerMat_{i}",
                    hideFlags = HideFlags.DontSave
                };
                mat.SetFloat(PropVeilOpacity, 0f);
                mat.SetFloat(PropLayerDensity, LayerDensities[i]);
                mat.SetFloat(PropLayerScrollScale, LayerScales[i]);
                mat.SetFloat(PropLayerScrollSpeed, LayerSpeeds[i]);
                mat.SetFloat(PropDayFactor, 1f);
                mat.SetFloat(PropEdgeFadeStart, i == 1 ? 0.58f : 0.66f);
                mat.SetFloat(PropSolidFillLock, i == 1 ? 1.0f : 0.0f);
                mat.renderQueue = 3200 + i;

                mr.sharedMaterial = mat;
                _layerGos[i] = go;
                _layerMats[i] = mat;
            }

            _rootGo.SetActive(false);
            _isVisible = false;
        }

        public void UpdateForAltitude(float altitudeAGL, Vector3 focusWorldPos, Camera cam, float dayFactor01, float dt)
        {
            if (_disposed)
                return;

            // 1. 纯数学不透明度曲线（无头单测完全确定性运行）
            float opacity;
            if (altitudeAGL <= FadeInStartM || altitudeAGL >= FadeOutEndM)
            {
                opacity = 0f;
            }
            else if (altitudeAGL < OpaqueStartM)
            {
                float t = Mathf.InverseLerp(FadeInStartM, OpaqueStartM, altitudeAGL);
                opacity = SmoothStep01(t);
            }
            else if (altitudeAGL <= OpaqueEndM)
            {
                opacity = 1.0f;
            }
            else
            {
                float t = Mathf.InverseLerp(OpaqueEndM, FadeOutEndM, altitudeAGL);
                opacity = 1.0f - SmoothStep01(t);
            }

            _cloudVeilOpacity = Mathf.Clamp01(opacity);

            // 2. 下行穿云前预热触发（仅每次下行触发 1 次）
            if (_isInOrbitSpace && !_descentPrewarmFired && altitudeAGL < DescentPrewarmAglM)
            {
                _descentPrewarmFired = true;
                DescentPrewarmCount++;
                OnDescentPrewarmRequested?.Invoke(new Vector2(focusWorldPos.x, focusWorldPos.z));
            }

            // 3. 满遮窗原子换景（仅状态翻转时触发 1 次）
            if (_cloudVeilOpacity >= OpaqueThreshold)
            {
                if (!_isInOrbitSpace && altitudeAGL >= SwitchToOrbitAglM)
                {
                    _isInOrbitSpace = true;
                    _descentPrewarmFired = false;
                    SwitchToOrbitCount++;
                    OnOpaqueCloudSwitch?.Invoke(true);
                }
                else if (_isInOrbitSpace && altitudeAGL <= SwitchToGroundAglM)
                {
                    _isInOrbitSpace = false;
                    _descentPrewarmFired = false;
                    SwitchToGroundCount++;
                    OnOpaqueCloudSwitch?.Invoke(false);
                }
            }

            // 4. 视觉更新（T0/T1/T4 零 DrawCall）
            bool show = _cloudVeilOpacity > 0.01f;
            _isVisible = show && _hasVisuals;
            if (!_hasVisuals || _rootGo == null)
                return;

            if (_rootGo.activeSelf != show)
            {
                _rootGo.SetActive(show);
            }
            if (!show)
                return;

            Vector3 camPos = cam != null ? cam.transform.position : focusWorldPos + Vector3.up * altitudeAGL;
            float dayClamped = Mathf.Clamp01(dayFactor01);

            // 层 0/2 保持世界空间水平视差圆盘；主遮蔽层 1 在高不透明度时贴近相机视前方向防止掠射看穿
            bool lockMainBillBoard = cam != null && _cloudVeilOpacity >= 0.80f;

            for (int i = 0; i < LayerCount; i++)
            {
                GameObject go = _layerGos[i];
                Material mat = _layerMats[i];
                if (go == null || mat == null)
                    continue;

                if (i == 1 && lockMainBillBoard)
                {
                    Transform ct = cam.transform;
                    float dist = Mathf.Max(cam.nearClipPlane + 2.5f, 4.0f);
                    go.transform.position = ct.position + ct.forward * dist;
                    go.transform.rotation = Quaternion.LookRotation(ct.forward, ct.up) * Quaternion.Euler(90f, 0f, 0f);
                    float coverScale = Mathf.Max(60f, dist * 8.0f);
                    go.transform.localScale = new Vector3(coverScale, 1f, coverScale);
                }
                else
                {
                    float layerY = LayerHeights[i] + focusWorldPos.y;
                    go.transform.position = new Vector3(camPos.x, layerY, camPos.z);
                    go.transform.rotation = Quaternion.identity;
                    go.transform.localScale = new Vector3(LayerRadii[i], 1f, LayerRadii[i]);
                }

                // 分层错峰不透明度：中间层率先满遮，上下层强化立体穿云感
                float layerOp = i == 1
                    ? _cloudVeilOpacity
                    : Mathf.Clamp01(_cloudVeilOpacity * (i == 0 ? 0.82f : 0.78f));
                mat.SetFloat(PropVeilOpacity, layerOp);
                mat.SetFloat(PropDayFactor, dayClamped);
            }
        }

        public void ResetToGround()
        {
            _cloudVeilOpacity = 0f;
            _isInOrbitSpace = false;
            _descentPrewarmFired = false;
            _isVisible = false;
            if (_rootGo != null)
            {
                _rootGo.SetActive(false);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _isVisible = false;

            if (_layerMats != null)
            {
                for (int i = 0; i < _layerMats.Length; i++)
                {
                    DestroyObj(_layerMats[i]);
                    _layerMats[i] = null;
                }
            }
            if (_layerGos != null)
            {
                for (int i = 0; i < _layerGos.Length; i++)
                {
                    DestroyObj(_layerGos[i]);
                    _layerGos[i] = null;
                }
            }
            DestroyObj(_discMesh);
            DestroyObj(_rootGo);
        }

        private static float SmoothStep01(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        private static Mesh BuildDiscMesh(int segments)
        {
            int segs = Mathf.Clamp(segments, 16, 64);
            Vector3[] verts = new Vector3[segs + 1];
            Vector2[] uvs = new Vector2[segs + 1];
            Color[] colors = new Color[segs + 1];
            int[] tris = new int[segs * 3];

            verts[0] = Vector3.zero;
            uvs[0] = new Vector2(0.5f, 0.5f);
            colors[0] = Color.white;

            for (int i = 0; i < segs; i++)
            {
                float rad = (i / (float)segs) * Mathf.PI * 2f;
                float cx = Mathf.Cos(rad);
                float sz = Mathf.Sin(rad);
                verts[i + 1] = new Vector3(cx, 0f, sz);
                uvs[i + 1] = new Vector2(0.5f + cx * 0.5f, 0.5f + sz * 0.5f);
                colors[i + 1] = new Color(1f, 1f, 1f, 0f);

                int next = (i + 1) % segs;
                int tBase = i * 3;
                tris[tBase + 0] = 0;
                tris[tBase + 1] = next + 1;
                tris[tBase + 2] = i + 1;
            }

            Mesh mesh = new Mesh
            {
                name = "TerrainV6_CloudVeilDiscMesh",
                hideFlags = HideFlags.DontSave
            };
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.colors = colors;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.bounds = new Bounds(Vector3.zero, new Vector3(2f, 0.5f, 2f));
            return mesh;
        }

        private static void DestroyObj(UnityEngine.Object obj)
        {
            if (obj == null)
                return;
            if (Application.isPlaying)
                UnityEngine.Object.Destroy(obj);
            else
                UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
