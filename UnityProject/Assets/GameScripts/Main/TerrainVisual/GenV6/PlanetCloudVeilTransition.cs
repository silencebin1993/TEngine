using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 3 层高空稀疏飘浮穿云层与无缝轨道融合协调器（彻底移除全屏白幕遮挡，0 新增贴图显存）。
    /// 支持无头模式（parent == null）：纯数学状态机可直接被 EditMode 自检驱动。
    /// - 钟形稀疏云包络：[SparseCloudMinAglM .. SparseCloudMaxAglM]（默认 180..560m）内平滑淡入淡出，
    ///   峰值严格受 SparseCloudDensity（默认 0.34，硬上限 <= 0.65）约束，永远能透过云隙看见大地或星球；
    /// - 连续融接因子 GroundToGlobeBlend01 = SmoothStep(280m, 540m, altitudeAGL)，取代满遮硬切；
    /// - 3 层云盘恒定停留在真实世界大气高度（默认约 210m / 310m / 420m），按风向缓慢漂移，永不锁死相机镜头。
    /// </summary>
    public sealed class PlanetCloudVeilTransition : IDisposable
    {
        public const string CloudVeilShaderName = "BinGames/Terrain/PlanetCloudVeilV6";

        private const float DefaultBlendStartM = 280f;
        private const float DefaultBlendEndM = 540f;
        private const float DefaultSparseMinAglM = 180f;
        private const float DefaultSparseMaxAglM = 560f;
        private const float DefaultSparseDensity = 0.34f;
        private const float MaxSparseDensityCap = 0.65f;
        private const float OrbitEnterBlendThreshold = 0.55f;
        private const float OrbitExitBlendThreshold = 0.45f;
        private const float DescentPrewarmOffsetM = 60f;
        private const int LayerCount = 3;

        private static readonly int PropVeilOpacity = Shader.PropertyToID("_VeilOpacity");
        private static readonly int PropLayerDensity = Shader.PropertyToID("_LayerDensity");
        private static readonly int PropLayerScrollScale = Shader.PropertyToID("_LayerScrollScale");
        private static readonly int PropLayerScrollSpeed = Shader.PropertyToID("_LayerScrollSpeed");
        private static readonly int PropDayFactor = Shader.PropertyToID("_DayFactor");
        private static readonly int PropEdgeFadeStart = Shader.PropertyToID("_EdgeFadeStart");
        private static readonly int PropLayerSeed = Shader.PropertyToID("_LayerSeed");

        // 3 层云盘在 [SparseCloudMinAglM .. SparseCloudMaxAglM] 内的归一化高度分布：默认对应 210m / 310m / 420m
        private static readonly float[] LayerHeightFractions = { 0.08f, 0.34f, 0.63f };
        private static readonly float[] LayerRadii = { 1150f, 1480f, 1820f };
        private static readonly float[] LayerDensities = { 0.85f, 1.00f, 0.72f };
        private static readonly float[] LayerScales = { 0.0016f, 0.0022f, 0.0012f };
        private static readonly float[] LayerSpeedMults = { 1.15f, 0.90f, 0.65f };
        private static readonly float[] LayerSeeds = { 0.13f, 1.47f, 2.89f };
        private static readonly float[] LayerOpacityWeights = { 0.88f, 1.00f, 0.76f };

        private readonly GameObject _rootGo;
        private readonly GameObject[] _layerGos;
        private readonly Material[] _layerMats;
        private readonly Mesh _discMesh;
        private readonly bool _hasVisuals;

        private float _cloudVeilOpacity;
        private float _groundToGlobeBlend01;
        private float _prevAltitudeAGL;
        private bool _hasPrevAltitude;
        private bool _isInOrbitSpace;
        private bool _isVisible;
        private bool _descentPrewarmFired;
        private bool _disposed;

        public float CloudVeilOpacity => _cloudVeilOpacity;
        public float GroundToGlobeBlend01 => _groundToGlobeBlend01;
        public bool IsSparseCloudMode => true;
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
                mat.SetFloat(PropLayerScrollSpeed, 0.012f * LayerSpeedMults[i]);
                mat.SetFloat(PropDayFactor, 1f);
                mat.SetFloat(PropEdgeFadeStart, i == 1 ? 0.56f : 0.62f);
                mat.SetFloat(PropLayerSeed, LayerSeeds[i]);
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
            {
                return;
            }

            TerrainSeamlessRuntimeConfig cfg = TerrainSeamlessRuntimeConfig.Current.IsInitialized
                ? TerrainSeamlessRuntimeConfig.Current
                : TerrainSeamlessRuntimeConfig.Default;

            float blendStart = IsValidPositive(cfg.GroundToGlobeBlendStartAglM) ? cfg.GroundToGlobeBlendStartAglM : DefaultBlendStartM;
            float blendEnd = Mathf.Max(blendStart + 20f, IsValidPositive(cfg.GroundToGlobeBlendEndAglM) ? cfg.GroundToGlobeBlendEndAglM : DefaultBlendEndM);
            float sparseMin = IsValidPositive(cfg.SparseCloudMinAglM) ? cfg.SparseCloudMinAglM : DefaultSparseMinAglM;
            float sparseMax = Mathf.Max(sparseMin + 20f, IsValidPositive(cfg.SparseCloudMaxAglM) ? cfg.SparseCloudMaxAglM : DefaultSparseMaxAglM);

            float sparseDensity = (!float.IsNaN(cfg.SparseCloudDensity) && !float.IsInfinity(cfg.SparseCloudDensity))
                ? Mathf.Clamp(cfg.SparseCloudDensity, 0f, MaxSparseDensityCap)
                : DefaultSparseDensity;
            float driftSpeed = (!float.IsNaN(cfg.SparseCloudDriftSpeed) && !float.IsInfinity(cfg.SparseCloudDriftSpeed))
                ? Mathf.Clamp(cfg.SparseCloudDriftSpeed, 0f, 0.08f)
                : 0.012f;

            // 1. 地面 <-> 星球连续融合权重 [0..1]
            _groundToGlobeBlend01 = SmoothStep01(Mathf.InverseLerp(blendStart, blendEnd, altitudeAGL));

            // 2. 钟形稀疏飘浮云层包络（永不满遮，永远保留晴朗云隙）
            float envelope = 0f;
            if (altitudeAGL > sparseMin && altitudeAGL < sparseMax)
            {
                float u = (altitudeAGL - sparseMin) / (sparseMax - sparseMin);
                float fadeIn = SmoothStep01(u / 0.35f);
                float fadeOut = SmoothStep01((1f - u) / 0.32f);
                envelope = fadeIn * fadeOut;
            }
            _cloudVeilOpacity = Mathf.Clamp(envelope * sparseDensity, 0f, MaxSparseDensityCap);

            // 3. 下行穿越 blendEnd + 60m 时触发 1 次地面预热（严格仅下行触发）
            bool isDescending = _hasPrevAltitude && altitudeAGL < _prevAltitudeAGL - 0.01f;
            float prewarmAgl = blendEnd + DescentPrewarmOffsetM;
            if (_isInOrbitSpace && isDescending && !_descentPrewarmFired && altitudeAGL < prewarmAgl)
            {
                _descentPrewarmFired = true;
                DescentPrewarmCount++;
                OnDescentPrewarmRequested?.Invoke(new Vector2(focusWorldPos.x, focusWorldPos.z));
            }

            // 4. 滞回轨道空间状态翻转（0.55 进入轨道 / 0.45 回到地表，防边界抖动）
            if (!_isInOrbitSpace && _groundToGlobeBlend01 >= OrbitEnterBlendThreshold)
            {
                _isInOrbitSpace = true;
                _descentPrewarmFired = false;
                SwitchToOrbitCount++;
                OnOpaqueCloudSwitch?.Invoke(true);
            }
            else if (_isInOrbitSpace && _groundToGlobeBlend01 <= OrbitExitBlendThreshold)
            {
                _isInOrbitSpace = false;
                _descentPrewarmFired = false;
                SwitchToGroundCount++;
                OnOpaqueCloudSwitch?.Invoke(false);
            }

            _prevAltitudeAGL = altitudeAGL;
            _hasPrevAltitude = true;

            // 5. 世界空间三层真实高空稀疏云盘更新（T0/T1/T4 零 DrawCall，永不锁镜头白幕）
            bool show = _cloudVeilOpacity > 0.005f;
            _isVisible = show && _hasVisuals;
            if (!_hasVisuals || _rootGo == null)
            {
                return;
            }

            if (_rootGo.activeSelf != show)
            {
                _rootGo.SetActive(show);
            }
            if (!show)
            {
                return;
            }

            Vector3 camPos = cam != null ? cam.transform.position : focusWorldPos + Vector3.up * altitudeAGL;
            float anchorX = Mathf.Lerp(focusWorldPos.x, camPos.x, 0.65f);
            float anchorZ = Mathf.Lerp(focusWorldPos.z, camPos.z, 0.65f);
            float dayClamped = Mathf.Clamp01(dayFactor01);
            float cloudSpan = sparseMax - sparseMin;

            for (int i = 0; i < LayerCount; i++)
            {
                GameObject go = _layerGos[i];
                Material mat = _layerMats[i];
                if (go == null || mat == null)
                {
                    continue;
                }

                float layerY = focusWorldPos.y + sparseMin + cloudSpan * LayerHeightFractions[i];
                go.transform.position = new Vector3(anchorX, layerY, anchorZ);
                go.transform.rotation = Quaternion.identity;
                go.transform.localScale = new Vector3(LayerRadii[i], 1f, LayerRadii[i]);

                // 相机贴近单层云盘高度时柔和淡化，避免穿云瞬间出现生硬水平切面
                float verticalGap = Mathf.Abs(camPos.y - layerY);
                float nearPlaneSoft = Mathf.Lerp(0.32f, 1.0f, SmoothStep01(Mathf.InverseLerp(2f, 26f, verticalGap)));
                float layerOp = Mathf.Clamp(_cloudVeilOpacity * LayerOpacityWeights[i] * nearPlaneSoft, 0f, MaxSparseDensityCap);

                mat.SetFloat(PropVeilOpacity, layerOp);
                mat.SetFloat(PropLayerScrollSpeed, driftSpeed * LayerSpeedMults[i]);
                mat.SetFloat(PropDayFactor, dayClamped);
            }
        }

        public void ResetToGround()
        {
            _cloudVeilOpacity = 0f;
            _groundToGlobeBlend01 = 0f;
            _prevAltitudeAGL = 0f;
            _hasPrevAltitude = false;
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
            {
                return;
            }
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

        private static bool IsValidPositive(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v) && v > 1.0f;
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
            {
                return;
            }
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(obj);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(obj);
            }
        }
    }
}
