using System;
using BinGames.Sim.TerrainGenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 3D 星球轨道球体与 Macro Atlas 烘焙渲染器（总计 <= 3 DrawCalls，零常驻泄漏）：
    /// - 3 层极轻程序化 UV 球（本体 64×48 / 流动云壳 48×32 / 瑞利大气辉光壳 48×32）；
    /// - 球体顶点约定 (u=0.5, v=0.5) 直接朝向 +Y（相机俯视正下方），+u 对应 +X（东）、+v 对应 +Z（北），
    ///   使出云瞬间看到的陆海格局与刚刚离开的地表无缝对齐，且零极点扭曲；
    /// - 严格遵守 FGR-GEN-041 防剧透硬锁：whiteTideRevealed == false 时白潮区 100% 按普通荒原/温带显色，whiteTidePixelCount == 0。
    /// </summary>
    public sealed class PlanetOrbitalGlobeRenderer : IDisposable
    {
        public const string GlobeShaderName = "BinGames/Terrain/PlanetOrbitalGlobeV6";

        private const float DefaultGlobeRadius = 420f;
        private const float CloudShellScale = 1.014f;
        private const float AtmosphereShellScale = 1.052f;
        private const float WorldMetersPerRad = 950f;
        private const float PlayableHalfSpanM = 1350f;
        private const int RuntimeBakeWidth = 1024;
        private const int RuntimeBakeHeight = 512;

        private static readonly int PropMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int PropLayerMode = Shader.PropertyToID("_LayerMode");
        private static readonly int PropSunDir = Shader.PropertyToID("_SunDir");
        private static readonly int PropSunColor = Shader.PropertyToID("_SunColor");
        private static readonly int PropDayFactor = Shader.PropertyToID("_DayFactor");
        private static readonly int PropSrcBlend = Shader.PropertyToID("_SrcBlend");
        private static readonly int PropDstBlend = Shader.PropertyToID("_DstBlend");
        private static readonly int PropZWrite = Shader.PropertyToID("_ZWrite");
        private static readonly int PropCull = Shader.PropertyToID("_Cull");

        private readonly GameObject _root;
        private readonly GameObject _surfaceGo;
        private readonly GameObject _cloudGo;
        private readonly GameObject _atmoGo;
        private readonly Mesh _surfaceMesh;
        private readonly Mesh _cloudMesh;
        private readonly Mesh _atmoMesh;
        private readonly Material _surfaceMat;
        private readonly Material _cloudMat;
        private readonly Material _atmoMat;

        private Texture2D _bakedMacroTex;
        private uint _bakedSeed;
        private int _bakedCoreX;
        private int _bakedCoreY;
        private bool _bakedWhiteTide;
        private bool _hasBaked;

        private float _orbitYawDeg;
        private float _orbitPitchDeg;
        private Vector3 _globeCenterWS;
        private bool _visible;
        private bool _disposed;

        public bool Visible => _visible && _root != null && _root.activeSelf;
        public float GlobeRadius => DefaultGlobeRadius;
        public int DrawMeshCount => (_surfaceGo != null ? 1 : 0) + (_cloudGo != null ? 1 : 0) + (_atmoGo != null ? 1 : 0);

        public PlanetOrbitalGlobeRenderer(Transform parent = null)
        {
            _root = new GameObject("TerrainV6_OrbitalGlobe")
            {
                hideFlags = HideFlags.DontSave,
            };
            if (parent != null)
            {
                _root.transform.SetParent(parent, false);
            }
            _root.SetActive(false);

            Shader sh = Shader.Find(GlobeShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
            if (sh != null)
            {
                // 层 0：星球地表（不透明）
                _surfaceMesh = BuildTopFacingUvSphere(64, 48, DefaultGlobeRadius, "PlanetOrbitalSurfaceMesh");
                _surfaceMat = CreateLayerMaterial(sh, "PlanetOrbitalSurfaceMat", 0f, BlendMode.One, BlendMode.Zero, zWrite: 1f, CullMode.Back, (int)RenderQueue.Geometry);
                _surfaceGo = CreateMeshChild(_root.transform, "GlobeSurface", _surfaceMesh, _surfaceMat);

                // 层 1：流动云壳（半透明）
                _cloudMesh = BuildTopFacingUvSphere(48, 32, DefaultGlobeRadius * CloudShellScale, "PlanetOrbitalCloudMesh");
                _cloudMat = CreateLayerMaterial(sh, "PlanetOrbitalCloudMat", 1f, BlendMode.SrcAlpha, BlendMode.OneMinusSrcAlpha, zWrite: 0f, CullMode.Back, (int)RenderQueue.Transparent);
                _cloudGo = CreateMeshChild(_root.transform, "GlobeClouds", _cloudMesh, _cloudMat);

                // 层 2：瑞利大气 Fresnel 辉光壳（Additive）
                _atmoMesh = BuildTopFacingUvSphere(48, 32, DefaultGlobeRadius * AtmosphereShellScale, "PlanetOrbitalAtmoMesh");
                _atmoMat = CreateLayerMaterial(sh, "PlanetOrbitalAtmoMat", 2f, BlendMode.One, BlendMode.One, zWrite: 0f, CullMode.Back, (int)RenderQueue.Transparent + 10);
                _atmoGo = CreateMeshChild(_root.transform, "GlobeAtmosphere", _atmoMesh, _atmoMat);
            }
        }

        public void EnsureBaked(TerrainV6MacroPlan plan, bool whiteTideRevealed)
        {
            if (_disposed || plan == null || !plan.IsCreated)
            {
                return;
            }
            if (_hasBaked &&
                _bakedSeed == plan.PlanetSeed &&
                _bakedCoreX == plan.Planet.CoreX &&
                _bakedCoreY == plan.Planet.CoreY &&
                _bakedWhiteTide == whiteTideRevealed &&
                _bakedMacroTex != null)
            {
                return;
            }

            SafeDestroy(_bakedMacroTex);
            _bakedMacroTex = BakePlanetMacroTextureForTest(
                plan,
                whiteTideRevealed,
                out _,
                RuntimeBakeWidth,
                RuntimeBakeHeight);

            _bakedSeed = plan.PlanetSeed;
            _bakedCoreX = plan.Planet.CoreX;
            _bakedCoreY = plan.Planet.CoreY;
            _bakedWhiteTide = whiteTideRevealed;
            _hasBaked = _bakedMacroTex != null;

            if (_surfaceMat != null && _bakedMacroTex != null)
            {
                _surfaceMat.SetTexture(PropMainTex, _bakedMacroTex);
            }
        }

        public void SetVisible(bool visible)
        {
            if (_disposed)
            {
                return;
            }
            _visible = visible;
            if (_root != null && _root.activeSelf != visible)
            {
                _root.SetActive(visible);
            }
        }

        public void SetOrbitAngles(float yawDeg, float pitchDeg)
        {
            _orbitYawDeg = Mathf.Repeat(yawDeg + 180f, 360f) - 180f;
            _orbitPitchDeg = Mathf.Clamp(pitchDeg, -78f, 78f);
            ApplyGlobeRotation();
        }

        public void AddOrbitDrag(float deltaYawDeg, float deltaPitchDeg)
        {
            SetOrbitAngles(_orbitYawDeg + deltaYawDeg, _orbitPitchDeg + deltaPitchDeg);
        }

        public void UpdateOrbitalView(Camera cam, Vector3 anchorWorldPos, float dayFactor01, float dt)
        {
            if (_disposed || !Visible || _root == null)
            {
                return;
            }

            // 将球顶切点锚定在焦点地表附近，出云瞬间自然展开曲率星球，1500m 轨道整球完整入画
            _globeCenterWS = new Vector3(anchorWorldPos.x, anchorWorldPos.y - DefaultGlobeRadius, anchorWorldPos.z);
            _root.transform.position = _globeCenterWS;
            ApplyGlobeRotation();

            // 同步主太阳方向与色温
            Vector3 sunDir = new Vector3(-0.52f, 0.48f, 0.70f).normalized;
            Color sunCol = new Color(1.0f, 0.96f, 0.89f, 1.0f);
            if (RenderSettings.sun != null)
            {
                Vector3 d = -RenderSettings.sun.transform.forward;
                if (d.sqrMagnitude > 1e-4f) sunDir = d.normalized;
                sunCol = RenderSettings.sun.color;
            }
            float dayClamped = Mathf.Clamp01(dayFactor01);

            ApplyLightingUniforms(_surfaceMat, sunDir, sunCol, dayClamped);
            ApplyLightingUniforms(_cloudMat, sunDir, sunCol, dayClamped);
            ApplyLightingUniforms(_atmoMat, sunDir, sunCol, dayClamped);

            // 轨道云壳极缓慢自旋增强太空生机感
            if (_cloudGo != null && dt > 0f)
            {
                _cloudGo.transform.Rotate(Vector3.up, dt * 0.45f, Space.Self);
            }
        }

        /// <summary>
        /// 射线与 3D 星球球体求交，并逆投影为精确世界地面坐标 XZ（供点击星球表面触发穿云俯冲）。
        /// </summary>
        public bool TryPickSurfaceXZ(Ray screenRay, out Vector2 worldXZ)
        {
            worldXZ = Vector2.zero;
            if (_disposed || !Visible || _root == null)
            {
                return false;
            }

            Vector3 oc = screenRay.origin - _globeCenterWS;
            Vector3 dir = screenRay.direction.normalized;
            float b = Vector3.Dot(oc, dir);
            float c = Vector3.Dot(oc, oc) - DefaultGlobeRadius * DefaultGlobeRadius;
            float disc = b * b - c;
            if (disc < 0f)
            {
                return false;
            }

            float sqrtD = Mathf.Sqrt(disc);
            float t = -b - sqrtD;
            if (t <= 0f)
            {
                t = -b + sqrtD;
                if (t <= 0f)
                {
                    return false;
                }
            }

            Vector3 hitWS = screenRay.origin + dir * t;
            Vector3 localNormal = Quaternion.Inverse(_root.transform.rotation) * ((hitWS - _globeCenterWS) / DefaultGlobeRadius);
            localNormal.Normalize();

            // 逆解 BuildTopFacingUvSphere 映射：x = cos(lat)*sin(lon), y = cos(lat)*cos(lon), z = sin(lat)
            float lat = Mathf.Asin(Mathf.Clamp(localNormal.z, -1f, 1f));
            float lon = Mathf.Atan2(localNormal.x, localNormal.y);
            float wx = Mathf.Clamp(_bakedCoreX + lon * WorldMetersPerRad, _bakedCoreX - PlayableHalfSpanM, _bakedCoreX + PlayableHalfSpanM);
            float wz = Mathf.Clamp(_bakedCoreY + lat * WorldMetersPerRad, _bakedCoreY - PlayableHalfSpanM, _bakedCoreY + PlayableHalfSpanM);
            worldXZ = new Vector2(wx, wz);
            return true;
        }

        /// <summary>
        /// 静态可测星球 Macro Atlas 烘焙器（EditMode 无渲染节点可直接调用）：
        /// 从唯一真源 <see cref="TerrainV6MacroPlan"/> 采样陆海/山脉/草原/林带/荒漠/河道，并严格执行 FGR-GEN-041 防剧透硬锁：
        /// - whiteTideRevealed == false：任何 BiomeId=5 区域 100% 按普通荒原/温带显色，whiteTidePixelCount 严格为 0；
        /// - whiteTideRevealed == true ：显色白潮苍白雾化滩头并累加 whiteTidePixelCount > 0。
        /// </summary>
        public static Texture2D BakePlanetMacroTextureForTest(
            TerrainV6MacroPlan plan,
            bool whiteTideRevealed,
            out int whiteTidePixelCount,
            int width = 512,
            int height = 256)
        {
            whiteTidePixelCount = 0;
            int w = Mathf.Clamp(width, 32, 2048);
            int h = Mathf.Clamp(height, 16, 1024);

            var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: true, linear: false)
            {
                name = "PlanetOrbitalMacroAtlas_Runtime",
                wrapModeU = TextureWrapMode.Repeat,
                wrapModeV = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 2,
                hideFlags = HideFlags.DontSave,
            };

            var pixels = new Color32[w * h];
            if (plan == null || !plan.IsCreated)
            {
                Color32 fallback = new Color32(48, 92, 138, 255);
                for (int i = 0; i < pixels.Length; i++) pixels[i] = fallback;
                tex.SetPixels32(pixels);
                tex.Apply(true, false);
                return tex;
            }

            uint seed = plan.PlanetSeed;
            int coreX = plan.Planet.CoreX;
            int coreY = plan.Planet.CoreY;
            bool hasOcean = plan.Planet.HasOcean != 0;
            bool hasWtReserve = plan.TryGetWhiteTideReserve(out int wtCx, out int wtCy, out int wtR);
            float wtRadiusSafe = Mathf.Max(60f, wtR);

            // 粗网格采样可玩大陆核心区（<= 128×64 点，单次耗时 < 25ms），再做 3×3 高斯低通与连续通道双线性放大，根治离散锯齿块
            int gridW = Mathf.Clamp(w / 4, 32, 128);
            int gridH = Mathf.Clamp(h / 4, 16, 64);
            int gridCount = gridW * gridH;
            var gridHeight = new float[gridCount];
            var gridWaterDepth = new float[gridCount];
            var gridOcean = new float[gridCount];
            var gridLandR = new float[gridCount];
            var gridLandG = new float[gridCount];
            var gridLandB = new float[gridCount];
            var gridWhiteTide = new float[gridCount];

            const float lonSpan = 1.45f; // ~±1377m 覆盖核心、四阵营、草原、丛林、外海与白潮预留区
            const float latSpan = 1.25f; // ~±1187m

            for (int gy = 0; gy < gridH; gy++)
            {
                float vGrid = (gy + 0.5f) / gridH;
                float lat = (vGrid - 0.5f) * 2f * latSpan;
                float wz = coreY + lat * WorldMetersPerRad;
                int row = gy * gridW;

                for (int gx = 0; gx < gridW; gx++)
                {
                    float uGrid = (gx + 0.5f) / gridW;
                    float lon = (uGrid - 0.5f) * 2f * lonSpan;
                    float wx = coreX + lon * WorldMetersPerRad;

                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    int idx = row + gx;
                    gridHeight[idx] = s.Height;
                    gridWaterDepth[idx] = Mathf.Max(0f, s.WaterDepth);
                    // 连续海陆权重（避免硬 0/1 阶梯导致海岸线方块化）
                    float depthOcean = SmoothStep01(-0.12f, 0.35f, TerrainV6Const.DefaultWaterLevelY - s.Height);
                    gridOcean[idx] = s.IsOcean != 0 ? 1f : depthOcean;

                    // FGR-GEN-041 防剧透隔离：粗网格底色永远不提前混入白潮色，白潮标志独立通道门控
                    byte b = s.DominantBiome;
                    if (b == BiomeIdV6.WhiteTideBeachhead)
                    {
                        gridWhiteTide[idx] = whiteTideRevealed ? 1f : 0f;
                        b = plan.Planet.FringeBiomeId;
                    }
                    Color baseBioCol = ResolveBiomeOrbitalColor(b, s.Height, 0.5f);
                    gridLandR[idx] = baseBioCol.r;
                    gridLandG[idx] = baseBioCol.g;
                    gridLandB[idx] = baseBioCol.b;
                }
            }

            // 1 遍 3×3 高斯低通滤波（[1,2,1; 2,4,2; 1,2,1]/16），彻底消除粗网格放大后的方块像素锯齿
            var scratch = new float[gridCount];
            GaussianBlur3x3InPlace(gridHeight, scratch, gridW, gridH);
            GaussianBlur3x3InPlace(gridWaterDepth, scratch, gridW, gridH);
            GaussianBlur3x3InPlace(gridOcean, scratch, gridW, gridH);
            GaussianBlur3x3InPlace(gridLandR, scratch, gridW, gridH);
            GaussianBlur3x3InPlace(gridLandG, scratch, gridW, gridH);
            GaussianBlur3x3InPlace(gridLandB, scratch, gridW, gridH);

            // 逐像素合成：核心大陆采用 FBM 海岸微扰动 + 连续双线性插值，远半球无缝融接程序大洋/外大陆与极地冰盖
            for (int py = 0; py < h; py++)
            {
                float v = (py + 0.5f) / h;
                float lat = (v - 0.5f) * Mathf.PI;
                float absLat = Mathf.Abs(lat);
                int row = py * w;

                for (int px = 0; px < w; px++)
                {
                    float u = (px + 0.5f) / w;
                    float lon = (u - 0.5f) * (Mathf.PI * 2f);

                    float wx = coreX + lon * WorldMetersPerRad;
                    float wz = coreY + lat * WorldMetersPerRad;

                    // 球面连续噪声（极简 3D 方向哈希无接缝，确保左右经线拼接无硬缝）
                    float cosLat = Mathf.Cos(lat);
                    float sx = cosLat * Mathf.Sin(lon);
                    float sy = cosLat * Mathf.Cos(lon);
                    float sz = Mathf.Sin(lat);
                    float contN = EvalSphereFbm(sx, sy, sz, seed);
                    float detailN = EvalSphereDetail(sx, sy, sz, seed ^ 0x51A7u);
                    float coastWarpU = (EvalSphereDetail(sx + 1.3f, sy - 0.7f, sz + 0.9f, seed ^ 0x9E37u) - 0.5f) * 0.022f;
                    float coastWarpV = (EvalSphereDetail(sx - 0.8f, sy + 1.4f, sz - 0.6f, seed ^ 0x7F4Au) - 0.5f) * 0.022f;

                    // 远半球自然行星底色（平滑海陆浅滩过渡，杜绝硬阈值像素锯齿）
                    float seaThresh = hasOcean ? 0.49f : 0.14f;
                    float farDeepT = Mathf.Clamp01((seaThresh - contN) / Mathf.Max(0.06f, seaThresh));
                    Color farOceanCol = Color.Lerp(new Color(0.11f, 0.36f, 0.54f), new Color(0.03f, 0.10f, 0.24f), farDeepT);

                    float landElev = Mathf.Clamp01((contN - seaThresh) / Mathf.Max(0.08f, 1f - seaThresh));
                    float aridBand = Mathf.Clamp01(1f - Mathf.Abs(absLat - 0.42f) * 2.5f) * detailN;
                    Color forest = new Color(0.19f, 0.33f, 0.18f);
                    Color prairie = new Color(0.38f, 0.44f, 0.25f);
                    Color desert = new Color(0.57f, 0.46f, 0.34f);
                    Color rockPeak = new Color(0.42f, 0.43f, 0.46f);
                    Color farLandCol = Color.Lerp(forest, prairie, Mathf.Clamp01(detailN * 1.25f));
                    farLandCol = Color.Lerp(farLandCol, desert, aridBand * 0.72f);
                    float farRockT = SmoothStep01(0.60f, 0.94f, landElev);
                    farLandCol = Color.Lerp(farLandCol, rockPeak, farRockT * 0.85f);
                    float farSnowT = SmoothStep01(0.80f, 0.98f, landElev);
                    farLandCol = Color.Lerp(farLandCol, new Color(0.88f, 0.91f, 0.96f), farSnowT * 0.90f);

                    float farLandMask = SmoothStep01(seaThresh - 0.028f, seaThresh + 0.028f, contN);
                    float farCoastalSand = SmoothStep01(seaThresh - 0.012f, seaThresh + 0.014f, contN) * (1f - SmoothStep01(seaThresh + 0.014f, seaThresh + 0.048f, contN));
                    farLandCol = Color.Lerp(farLandCol, new Color(0.58f, 0.54f, 0.40f), farCoastalSand * 0.42f);
                    Color farCol = Color.Lerp(farOceanCol, farLandCol, farLandMask);
                    float farWaterSpec = 1f - farLandMask;

                    // 叠加核心可玩大陆真源采样（带 FBM 微扰动消除一切直线/格状边界）
                    float uCore = (lon / (2f * lonSpan)) + 0.5f;
                    float vCore = (lat / (2f * latSpan)) + 0.5f;
                    float edgeU = 1f - SmoothStep01(0.36f, 0.50f, Mathf.Abs(uCore - 0.5f));
                    float edgeV = 1f - SmoothStep01(0.36f, 0.50f, Mathf.Abs(vCore - 0.5f));
                    float coreWeight = edgeU * edgeV;

                    Color finalCol = farCol;
                    float waterSpec = farWaterSpec;

                    if (coreWeight > 0.002f)
                    {
                        float uSample = Mathf.Clamp01(uCore + coastWarpU);
                        float vSample = Mathf.Clamp01(vCore + coastWarpV);
                        SampleBilinearGridSmooth(
                            gridHeight, gridWaterDepth, gridOcean,
                            gridLandR, gridLandG, gridLandB, gridWhiteTide,
                            gridW, gridH, uSample, vSample,
                            out float sHeight, out float sWaterDepth, out float sOcean,
                            out Color sLandCol, out float sWhiteTide);

                        // 细节明暗起伏调制连续平滑生态色（无任何硬 if 离散色块）
                        float microTone = Mathf.Lerp(0.88f, 1.12f, detailN);
                        Color coreLandCol = new Color(
                            Mathf.Clamp01(sLandCol.r * microTone),
                            Mathf.Clamp01(sLandCol.g * microTone),
                            Mathf.Clamp01(sLandCol.b * microTone),
                            1f);

                        // 河道浅溪平滑融合与高山岩脊/积雪渐变
                        float rivT = SmoothStep01(0.02f, 0.24f, sWaterDepth);
                        coreLandCol = Color.Lerp(coreLandCol, new Color(0.15f, 0.43f, 0.56f), rivT * 0.78f);

                        float rockT = SmoothStep01(11.5f, 20.0f, sHeight + (detailN - 0.5f) * 2.2f);
                        coreLandCol = Color.Lerp(coreLandCol, new Color(0.42f, 0.43f, 0.46f), rockT * 0.74f);

                        float snowT = SmoothStep01(18.0f, 25.5f, sHeight + (detailN - 0.5f) * 2.0f);
                        coreLandCol = Color.Lerp(coreLandCol, new Color(0.90f, 0.93f, 0.97f), snowT * 0.92f);

                        // 海岸浅滩与深海连续混合（无硬跳变，带自然青绿浅海与细微海岸线扰动）
                        float oceanSignal = Mathf.Max(sOcean, SmoothStep01(0.14f, 0.45f, sWaterDepth)) + (detailN - 0.5f) * 0.14f;
                        float waterBlend = SmoothStep01(0.36f, 0.64f, oceanSignal);
                        float dT = Mathf.Clamp01(Mathf.Max(sWaterDepth * 0.24f, SmoothStep01(0.48f, 0.96f, oceanSignal) * 0.85f));
                        Color coreOceanCol = Color.Lerp(new Color(0.14f, 0.44f, 0.58f), new Color(0.04f, 0.13f, 0.27f), dT);

                        // 滨海浅砂过渡带
                        float shoreBelt = SmoothStep01(0.24f, 0.44f, oceanSignal) * (1f - SmoothStep01(0.44f, 0.64f, oceanSignal));
                        coreLandCol = Color.Lerp(coreLandCol, new Color(0.58f, 0.55f, 0.42f), shoreBelt * 0.36f);

                        Color coreCol = Color.Lerp(coreLandCol, coreOceanCol, waterBlend);
                        float coreWater = Mathf.Max(waterBlend, rivT * 0.72f);

                        // FGR-GEN-041 防剧透硬锁：仅 whiteTideRevealed == true 时才显色白潮滩头并统计像素数
                        if (whiteTideRevealed)
                        {
                            float wtMask = SmoothStep01(0.25f, 0.65f, sWhiteTide);
                            if (hasWtReserve)
                            {
                                float dx = wx - wtCx;
                                float dz = wz - wtCy;
                                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                                float noiseR = wtRadiusSafe * (0.86f + 0.28f * detailN);
                                float resMask = 1f - SmoothStep01(noiseR * 0.82f, noiseR * 1.04f, dist);
                                wtMask = Mathf.Max(wtMask, resMask);
                            }
                            if (wtMask > 0.12f && coreWeight > 0.15f)
                            {
                                Color wtFrost = Color.Lerp(new Color(0.24f, 0.28f, 0.34f), new Color(0.86f, 0.91f, 0.97f), 0.58f + 0.36f * detailN);
                                coreCol = Color.Lerp(coreCol, wtFrost, wtMask * 0.92f);
                                coreWater = Mathf.Lerp(coreWater, 0.15f, wtMask);
                                whiteTidePixelCount++;
                            }
                        }

                        finalCol = Color.Lerp(farCol, coreCol, coreWeight);
                        waterSpec = Mathf.Lerp(waterSpec, coreWater, coreWeight);
                    }

                    // 极地冰盖（南北极高纬自然雪白冰原）
                    float polarLine = 1.18f + (detailN - 0.5f) * 0.16f;
                    float polarT = SmoothStep01(polarLine, polarLine + 0.20f, absLat);
                    if (polarT > 0.01f)
                    {
                        finalCol = Color.Lerp(finalCol, new Color(0.88f, 0.93f, 0.98f), polarT * 0.94f);
                        waterSpec = Mathf.Lerp(waterSpec, 0.45f, polarT);
                    }

                    byte r8 = (byte)Mathf.Clamp(Mathf.RoundToInt(finalCol.r * 255f), 0, 255);
                    byte g8 = (byte)Mathf.Clamp(Mathf.RoundToInt(finalCol.g * 255f), 0, 255);
                    byte b8 = (byte)Mathf.Clamp(Mathf.RoundToInt(finalCol.b * 255f), 0, 255);
                    byte a8 = (byte)Mathf.Clamp(Mathf.RoundToInt(waterSpec * 255f), 0, 255);
                    pixels[row + px] = new Color32(r8, g8, b8, a8);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(true, false);
            return tex;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _visible = false;

            SafeDestroy(_bakedMacroTex);
            _bakedMacroTex = null;
            SafeDestroy(_surfaceMat);
            SafeDestroy(_cloudMat);
            SafeDestroy(_atmoMat);
            SafeDestroy(_surfaceMesh);
            SafeDestroy(_cloudMesh);
            SafeDestroy(_atmoMesh);
            SafeDestroy(_root);
        }

        private void ApplyGlobeRotation()
        {
            if (_root != null)
            {
                _root.transform.rotation = Quaternion.Euler(_orbitPitchDeg, _orbitYawDeg, 0f);
            }
        }

        private static void ApplyLightingUniforms(Material mat, Vector3 sunDir, Color sunCol, float dayFactor)
        {
            if (mat == null) return;
            mat.SetVector(PropSunDir, new Vector4(sunDir.x, sunDir.y, sunDir.z, 0f));
            mat.SetColor(PropSunColor, sunCol);
            mat.SetFloat(PropDayFactor, dayFactor);
        }

        private static Material CreateLayerMaterial(
            Shader shader,
            string matName,
            float layerMode,
            BlendMode srcBlend,
            BlendMode dstBlend,
            float zWrite,
            CullMode cull,
            int renderQueue)
        {
            var mat = new Material(shader)
            {
                name = matName,
                renderQueue = renderQueue,
                hideFlags = HideFlags.DontSave,
            };
            mat.SetFloat(PropLayerMode, layerMode);
            mat.SetFloat(PropSrcBlend, (float)srcBlend);
            mat.SetFloat(PropDstBlend, (float)dstBlend);
            mat.SetFloat(PropZWrite, zWrite);
            mat.SetFloat(PropCull, (float)cull);
            return mat;
        }

        private static GameObject CreateMeshChild(Transform parent, string childName, Mesh mesh, Material mat)
        {
            var go = new GameObject(childName)
            {
                hideFlags = HideFlags.DontSave,
            };
            go.transform.SetParent(parent, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return go;
        }

        /// <summary>
        /// 构建顶心对齐 (+Y) 的 UV 球：u=0.5,v=0.5 -> (0,+R,0)，+u -> +X，+v -> +Z，零极点拉伸。
        /// </summary>
        private static Mesh BuildTopFacingUvSphere(int lonSegs, int latSegs, float radius, string meshName)
        {
            int cols = lonSegs + 1;
            int rows = latSegs + 1;
            int vertCount = cols * rows;
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[lonSegs * latSegs * 6];

            int vi = 0;
            for (int y = 0; y < rows; y++)
            {
                float v = y / (float)latSegs;
                float lat = (v - 0.5f) * Mathf.PI;
                float cosLat = Mathf.Cos(lat);
                float sinLat = Mathf.Sin(lat);

                for (int x = 0; x < cols; x++)
                {
                    float u = x / (float)lonSegs;
                    float lon = (u - 0.5f) * (Mathf.PI * 2f);
                    float nx = cosLat * Mathf.Sin(lon);
                    float ny = cosLat * Mathf.Cos(lon);
                    float nz = sinLat;

                    Vector3 n = new Vector3(nx, ny, nz);
                    norms[vi] = n;
                    verts[vi] = n * radius;
                    uvs[vi] = new Vector2(u, v);
                    vi++;
                }
            }

            int ti = 0;
            for (int y = 0; y < latSegs; y++)
            {
                int row0 = y * cols;
                int row1 = (y + 1) * cols;
                for (int x = 0; x < lonSegs; x++)
                {
                    int v00 = row0 + x;
                    int v10 = row0 + x + 1;
                    int v01 = row1 + x;
                    int v11 = row1 + x + 1;

                    // Unity 左手系外法线顺时针缠绕：Cross(v01-v00, v10-v00) = Cross(+Z, +X) = +Y（朝外）
                    tris[ti++] = v00;
                    tris[ti++] = v01;
                    tris[ti++] = v11;
                    tris[ti++] = v00;
                    tris[ti++] = v11;
                    tris[ti++] = v10;
                }
            }

            var mesh = new Mesh
            {
                name = meshName,
                hideFlags = HideFlags.DontSave,
            };
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void GaussianBlur3x3InPlace(float[] data, float[] scratch, int w, int h)
        {
            for (int y = 0; y < h; y++)
            {
                int y0 = y > 0 ? y - 1 : 0;
                int y2 = y < h - 1 ? y + 1 : h - 1;
                int r0 = y0 * w;
                int r1 = y * w;
                int r2 = y2 * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = x > 0 ? x - 1 : 0;
                    int x2 = x < w - 1 ? x + 1 : w - 1;
                    float sum = data[r0 + x0] + data[r0 + x] * 2f + data[r0 + x2]
                              + data[r1 + x0] * 2f + data[r1 + x] * 4f + data[r1 + x2] * 2f
                              + data[r2 + x0] + data[r2 + x] * 2f + data[r2 + x2];
                    scratch[r1 + x] = sum * 0.0625f;
                }
            }
            Array.Copy(scratch, data, w * h);
        }

        private static void SampleBilinearGridSmooth(
            float[] heights,
            float[] waterDepths,
            float[] oceans,
            float[] landR,
            float[] landG,
            float[] landB,
            float[] whiteTide,
            int gridW,
            int gridH,
            float u,
            float v,
            out float outH,
            out float outWaterDepth,
            out float outOcean,
            out Color outLandColor,
            out float outWhiteTide)
        {
            float fx = Mathf.Clamp(u * gridW - 0.5f, 0f, gridW - 1.0001f);
            float fy = Mathf.Clamp(v * gridH - 0.5f, 0f, gridH - 1.0001f);
            int x0 = Mathf.FloorToInt(fx);
            int y0 = Mathf.FloorToInt(fy);
            int x1 = Mathf.Min(x0 + 1, gridW - 1);
            int y1 = Mathf.Min(y0 + 1, gridH - 1);
            float tx = fx - x0;
            float ty = fy - y0;

            int i00 = y0 * gridW + x0;
            int i10 = y0 * gridW + x1;
            int i01 = y1 * gridW + x0;
            int i11 = y1 * gridW + x1;

            outH = Bilerp(heights, i00, i10, i01, i11, tx, ty);
            outWaterDepth = Bilerp(waterDepths, i00, i10, i01, i11, tx, ty);
            outOcean = Bilerp(oceans, i00, i10, i01, i11, tx, ty);
            float r = Bilerp(landR, i00, i10, i01, i11, tx, ty);
            float g = Bilerp(landG, i00, i10, i01, i11, tx, ty);
            float b = Bilerp(landB, i00, i10, i01, i11, tx, ty);
            outLandColor = new Color(r, g, b, 1f);
            outWhiteTide = Bilerp(whiteTide, i00, i10, i01, i11, tx, ty);
        }

        private static float Bilerp(float[] arr, int i00, int i10, int i01, int i11, float tx, float ty)
        {
            return Mathf.Lerp(Mathf.Lerp(arr[i00], arr[i10], tx), Mathf.Lerp(arr[i01], arr[i11], tx), ty);
        }

        private static Color ResolveBiomeOrbitalColor(byte biomeId, float heightY, float detailN)
        {
            Color baseCol;
            switch (biomeId)
            {
                case BiomeIdV6.ReturnValley:
                case BiomeIdV6.TemperateValley:
                    baseCol = Color.Lerp(new Color(0.30f, 0.43f, 0.20f), new Color(0.49f, 0.51f, 0.27f), detailN);
                    break;
                case BiomeIdV6.OvergrownJungle:
                    baseCol = Color.Lerp(new Color(0.14f, 0.28f, 0.14f), new Color(0.24f, 0.39f, 0.19f), detailN);
                    break;
                case BiomeIdV6.ShatteredCity:
                    baseCol = Color.Lerp(new Color(0.42f, 0.43f, 0.45f), new Color(0.54f, 0.51f, 0.46f), detailN);
                    break;
                case BiomeIdV6.FoundryOutpost:
                    baseCol = Color.Lerp(new Color(0.34f, 0.25f, 0.19f), new Color(0.48f, 0.34f, 0.24f), detailN);
                    break;
                case BiomeIdV6.SedimentLake:
                    baseCol = Color.Lerp(new Color(0.50f, 0.54f, 0.40f), new Color(0.68f, 0.70f, 0.58f), detailN);
                    break;
                case BiomeIdV6.HeatDeathDatacity:
                    baseCol = Color.Lerp(new Color(0.19f, 0.18f, 0.19f), new Color(0.32f, 0.24f, 0.21f), detailN);
                    break;
                case BiomeIdV6.WastelandFringe:
                    baseCol = Color.Lerp(new Color(0.52f, 0.44f, 0.32f), new Color(0.64f, 0.54f, 0.40f), detailN);
                    break;
                case BiomeIdV6.OceanShelf:
                    baseCol = Color.Lerp(new Color(0.62f, 0.56f, 0.42f), new Color(0.50f, 0.46f, 0.36f), detailN);
                    break;
                case 10: // PolarIcefield
                    baseCol = Color.Lerp(new Color(0.76f, 0.84f, 0.92f), new Color(0.90f, 0.94f, 0.98f), detailN);
                    break;
                case 11: // RedRockDesert
                    baseCol = Color.Lerp(new Color(0.58f, 0.33f, 0.22f), new Color(0.72f, 0.45f, 0.29f), detailN);
                    break;
                default:
                    baseCol = Color.Lerp(new Color(0.46f, 0.42f, 0.32f), new Color(0.56f, 0.50f, 0.38f), detailN);
                    break;
            }
            float shade = Mathf.Lerp(0.88f, 1.12f, Mathf.Clamp01((heightY + 2f) / 14f));
            return new Color(
                Mathf.Clamp01(baseCol.r * shade),
                Mathf.Clamp01(baseCol.g * shade),
                Mathf.Clamp01(baseCol.b * shade),
                1f);
        }

        private static float EvalSphereFbm(float x, float y, float z, uint seed)
        {
            float v = ValueNoise3(x * 2.1f, y * 2.1f, z * 2.1f, seed) * 0.56f;
            v += ValueNoise3(x * 4.4f + 5.1f, y * 4.4f - 3.7f, z * 4.4f + 2.3f, seed + 31u) * 0.29f;
            v += ValueNoise3(x * 9.2f - 4.3f, y * 9.2f + 7.1f, z * 9.2f - 6.2f, seed + 67u) * 0.15f;
            return v;
        }

        private static float EvalSphereDetail(float x, float y, float z, uint seed)
        {
            float v = ValueNoise3(x * 6.5f + 1.9f, y * 6.5f - 2.4f, z * 6.5f + 3.1f, seed) * 0.65f;
            v += ValueNoise3(x * 15.0f - 7.2f, y * 15.0f + 4.8f, z * 15.0f - 1.5f, seed + 101u) * 0.35f;
            return v;
        }

        private static float ValueNoise3(float x, float y, float z, uint seed)
        {
            int ix = Mathf.FloorToInt(x);
            int iy = Mathf.FloorToInt(y);
            int iz = Mathf.FloorToInt(z);
            float fx = x - ix;
            float fy = y - iy;
            float fz = z - iz;
            float ux = fx * fx * (3f - 2f * fx);
            float uy = fy * fy * (3f - 2f * fy);
            float uz = fz * fz * (3f - 2f * fz);

            float c000 = Hash3(ix, iy, iz, seed);
            float c100 = Hash3(ix + 1, iy, iz, seed);
            float c010 = Hash3(ix, iy + 1, iz, seed);
            float c110 = Hash3(ix + 1, iy + 1, iz, seed);
            float c001 = Hash3(ix, iy, iz + 1, seed);
            float c101 = Hash3(ix + 1, iy, iz + 1, seed);
            float c011 = Hash3(ix, iy + 1, iz + 1, seed);
            float c111 = Hash3(ix + 1, iy + 1, iz + 1, seed);

            float x00 = Mathf.Lerp(c000, c100, ux);
            float x10 = Mathf.Lerp(c010, c110, ux);
            float x01 = Mathf.Lerp(c001, c101, ux);
            float x11 = Mathf.Lerp(c011, c111, ux);
            return Mathf.Lerp(Mathf.Lerp(x00, x10, uy), Mathf.Lerp(x01, x11, uy), uz);
        }

        private static float Hash3(int x, int y, int z, uint seed)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)z * 1597334677u + seed * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0x00FFFFFFu) * (1f / 16777215f);
            }
        }

        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(1e-4f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        private static void SafeDestroy(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
