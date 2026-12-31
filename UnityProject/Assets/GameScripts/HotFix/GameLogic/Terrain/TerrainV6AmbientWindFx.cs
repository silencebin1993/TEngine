using System;
using System.Collections.Generic;
using System.Reflection;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 地球新地形实时动态风场生态特效系统（零 GC、零重资产强依赖、GPU Instanced、&lt;0.3ms）：
    /// 与 PlanetGrassV6 / PlanetFoliageV6 / PlanetGroundV6 共享同一套无 180° 反向冲突的连续阵风场，
    /// 驱动 3 类写实活体效果：
    /// 1) 树叶与花瓣随风飘落（4 色桶分批绘制：翠绿、嫩黄绿、秋金、花瓣粉白，贴地淡出）；
    /// 2) 草原贴地滚动风滚草（优先复用 PlanetEcoPackV6.AmbientTumbleweed，缺省自动程序化交叉细枝草球，遇水消散重生）；
    /// 3) 低空随风植物飞絮/蒲公英/花粉（昼亮夜敛，严守 Emission 保护口径）。
    /// </summary>
    public sealed class TerrainV6AmbientWindFx : MonoBehaviour
    {
        public const int DefaultLeafCount = 128;
        public const int DefaultTumbleweedCount = 12;
        public const int DefaultFluffCount = 96;

        private const int LeafColorBuckets = 4;
        private const int FluffColorBuckets = 2;
        private const int MaxLeafCapacity = 192;
        private const int MaxTumbleweedCapacity = 24;
        private const int MaxFluffCapacity = 144;

        private static readonly int PropEcoWindDir = Shader.PropertyToID("_EcoWindDir");
        private static readonly int PropEcoWindFieldParams = Shader.PropertyToID("_EcoWindFieldParams");
        private static readonly int PropEcoWindPatchParams = Shader.PropertyToID("_EcoWindPatchParams");
        private static readonly int PropEcoGrassFlowParams = Shader.PropertyToID("_EcoGrassFlowParams");
        private static readonly int PropBaseColor = Shader.PropertyToID("_BaseColor");
        private static readonly int PropColor = Shader.PropertyToID("_Color");

        private static readonly Color[] LeafBucketColors =
        {
            new Color(0.24f, 0.44f, 0.16f, 1f), // 翠绿
            new Color(0.50f, 0.60f, 0.21f, 1f), // 嫩黄绿
            new Color(0.74f, 0.50f, 0.16f, 1f), // 秋金
            new Color(0.95f, 0.84f, 0.86f, 1f), // 花瓣柔粉白
        };

        private static readonly Color[] FluffBucketColors =
        {
            new Color(1.00f, 0.97f, 0.87f, 0.72f), // 暖白蒲公英/芦苇絮
            new Color(0.99f, 0.91f, 0.64f, 0.58f), // 日光花粉
        };

        [Header("开关与密度")]
        public bool EnableLeaves = true;
        public bool EnableTumbleweeds = true;
        public bool EnableFluff = true;
        [Range(0, MaxLeafCapacity)] public int LeafCount = DefaultLeafCount;
        [Range(0, MaxTumbleweedCapacity)] public int TumbleweedCount = DefaultTumbleweedCount;
        [Range(0, MaxFluffCapacity)] public int FluffCount = DefaultFluffCount;
        [Range(0.2f, 2.5f)] public float WindSpeedMultiplier = 1.0f;
        [Range(0.1f, 1.0f)] public float DaylightFactor = 1.0f;

        private struct CachedWindGlobals
        {
            public float BaseAngle;
            public float BaseLean;
            public float GustStr;
            public float GustSpeed;
            public float MaxDeflect;
            public float DriftSpeed;
            public float InvTurbScale;
        }

        private struct LeafState
        {
            public Vector3 Pos;
            public Vector2 WindDir;
            public float Gust01;
            public float WindStr;
            public float VelY;
            public float Age;
            public float Life;
            public float Scale;
            public float Phase;
            public float SpinSpeed;
            public float GroundY;
            public byte Bucket;
            public bool HasGround;
        }

        private struct TumbleweedState
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public float Radius;
            public float Age;
            public float Life;
            public float HopPhase;
            public float HopAmp;
            public float Seed;
            public bool Active;
        }

        private struct FluffState
        {
            public Vector3 Pos;
            public float Age;
            public float Life;
            public float Scale;
            public float Phase;
            public float FloatSpeed;
            public float GroundY;
            public byte Bucket;
        }

        private TerrainV6GridSource _source;
        private PlanetEcoPackV6 _ecoPack;
        private Transform _cameraTransform;
        private Vector3 _originOffset;
        private bool _configured;
        private bool _resourcesReady;
        private bool _seeded;
        private float _simTime;
        private float _groundResampleTimer;
        private int _leafSliceFrame;
        private Vector3 _lastFocusPos;
        private uint _rngState = 0x5F3759DFu;

        private LeafState[] _leaves;
        private TumbleweedState[] _tumbleweeds;
        private FluffState[] _fluffs;

        private readonly Matrix4x4[][] _leafMatrices = new Matrix4x4[LeafColorBuckets][];
        private readonly int[] _leafBucketCounts = new int[LeafColorBuckets];
        private readonly Matrix4x4[] _tumbleweedMatrices = new Matrix4x4[MaxTumbleweedCapacity];
        private readonly Matrix4x4[][] _fluffMatrices = new Matrix4x4[FluffColorBuckets][];
        private readonly int[] _fluffBucketCounts = new int[FluffColorBuckets];

        private Mesh _leafMesh;
        private Mesh _proceduralTumbleweedMesh;
        private Mesh _activeTumbleweedMesh;
        private Mesh _fluffMesh;
        private Material[] _leafMats;
        private Material _tumbleweedMat;
        private Material[] _fluffMats;
        private MaterialPropertyBlock _fluffMpb;

        private static bool _tumbleweedFieldChecked;
        private static FieldInfo _tumbleweedMeshField;

        public bool IsConfigured => _configured;

        /// <summary>绑定连续地形源、生态资产包与目标相机（零强制重资产依赖，支持空 ecoPack 降级）。</summary>
        public void Configure(TerrainV6GridSource source, PlanetEcoPackV6 ecoPack, Transform cameraTransform)
        {
            _source = source;
            _ecoPack = ecoPack;
            _cameraTransform = cameraTransform;
            _configured = true;
            EnsureResources();
            _activeTumbleweedMesh = TryResolveEcoTumbleweedMesh(ecoPack) ?? _proceduralTumbleweedMesh;
            _seeded = false;
        }

        public void SetOriginOffset(Vector3 offset)
        {
            _originOffset = offset;
        }

        public void SetEnabled(bool leaves, bool tumbleweeds, bool fluff)
        {
            EnableLeaves = leaves;
            EnableTumbleweeds = tumbleweeds;
            EnableFluff = fluff;
        }

        /// <summary>
        /// 与 PlanetGrassV6.shader 中 EvalTurbulentWindField3D 严格逐系数同源的连续 3D 湍流无 180° 反向阵风场。
        /// 使用完全相同的确定性 3D 噪声种子（941/947/953/967/971）、平流速度与垂直切向扭曲，确保飘叶、风滚草与草浪一丝不差同步。
        /// </summary>
        public static void EvaluateWindAt(
            Vector2 worldXZ,
            float time,
            out Vector2 windDir,
            out float gust01,
            out float strength)
        {
            CachedWindGlobals g = ReadWindGlobals();
            EvaluateWindAtCached(in g, worldXZ, time, out windDir, out gust01, out strength);
        }

        private static CachedWindGlobals ReadWindGlobals()
        {
            Vector4 rawDir = Shader.GetGlobalVector(PropEcoWindDir);
            Vector4 rawField = Shader.GetGlobalVector(PropEcoWindFieldParams);
            Vector4 rawPatch = Shader.GetGlobalVector(PropEcoWindPatchParams);
            Vector4 rawFlow = Shader.GetGlobalVector(PropEcoGrassFlowParams);

            float rawX = rawDir.w > 0.5f ? rawDir.x : 0.819152f;
            float rawY = rawDir.w > 0.5f ? rawDir.y : 0.573576f;
            float rLen = Mathf.Max(Mathf.Sqrt(rawX * rawX + rawY * rawY), 1e-4f);
            float rawDeflect = rawField.w > 0.001f ? rawField.w : 1.08f;

            return new CachedWindGlobals
            {
                BaseAngle = Mathf.Atan2(rawY / rLen, rawX / rLen),
                BaseLean = rawField.x > 0.001f ? Mathf.Clamp(rawField.x, 0f, 0.65f) : 0.22f,
                GustStr = rawField.y > 0.001f ? Mathf.Clamp(rawField.y, 0f, 1.50f) : 0.78f,
                GustSpeed = rawField.z > 0.001f ? Mathf.Clamp(rawField.z, 0.2f, 12.0f) : 3.80f,
                MaxDeflect = Mathf.Min(Mathf.Clamp(rawDeflect, 0.1f, 1.22173f), 1.08f),
                DriftSpeed = rawPatch.z > 0.0005f ? rawPatch.z : 0.055f,
                InvTurbScale = rawFlow.w > 0.0005f ? Mathf.Clamp(rawFlow.w, 1f / 100f, 1f / 8f) : (1f / 16.0f),
            };
        }

        private static void EvaluateWindAtCached(
            in CachedWindGlobals g,
            Vector2 worldXZ,
            float time,
            out Vector2 windDir,
            out float gust01,
            out float strength)
        {
            // 全局缓慢漂移主风向角（±19° 柔和演变，逐系数对齐 PlanetGrassV6.shader）
            float theta0 = g.BaseAngle
                           + 0.22f * Mathf.Sin(time * g.DriftSpeed)
                           + 0.11f * Mathf.Sin(time * (g.DriftSpeed * 0.43f) + 1.7f);
            float c0 = Mathf.Cos(theta0);
            float s0 = Mathf.Sin(theta0);
            Vector2 d0 = new Vector2(c0, s0);
            Vector2 p0 = new Vector2(-s0, c0);

            Vector2 advectXZ = worldXZ - d0 * (time * (g.GustSpeed * 1.15f));
            float along = advectXZ.x * d0.x + advectXZ.y * d0.y;
            float across = advectXZ.x * p0.x + advectXZ.y * p0.y;

            // 层 1 + 层 2 各向异性 3D 湍流平流 + 垂直切向扭曲（与 PlanetGrassV6.shader 逐系数同源）
            float warpPerp = (GrassDetValueNoise3D(along * (g.InvTurbScale * 0.72f), across * (g.InvTurbScale * 0.48f), time * 0.22f, 941) - 0.5f) * 1.15f;
            float nGust1 = GrassDetValueNoise3D(along * (g.InvTurbScale * 1.25f) + warpPerp * 0.55f, across * (g.InvTurbScale * 0.62f) + warpPerp, time * 0.28f, 947);
            float nGust2 = GrassDetValueNoise3D(along * (g.InvTurbScale * 2.45f) - time * 0.16f, across * (g.InvTurbScale * 1.35f) + warpPerp * 0.85f, time * 0.54f, 953);

            float rawTurb = nGust1 * 0.64f + nGust2 * 0.36f;
            float gustEnv = Mathf.Pow(SmoothStep(0.25f, 0.68f, rawTurb), 1.15f);

            // 连续 3D 湍流风向偏转（严格限幅 ±maxDeflect 绝不 180° 顶牛）
            float nDir1 = GrassDetValueNoise3D(advectXZ.x * (g.InvTurbScale * 0.58f), advectXZ.y * (g.InvTurbScale * 0.58f), time * 0.18f, 967);
            float nDir2 = GrassDetValueNoise3D(advectXZ.x * (g.InvTurbScale * 1.35f) + 11.3f, advectXZ.y * (g.InvTurbScale * 1.35f) - 7.9f, time * 0.34f, 971);
            float dirNoise = (nDir1 * 0.68f + nDir2 * 0.32f) * 2.0f - 1.0f;
            float gustAngle = theta0 + dirNoise * g.MaxDeflect;

            windDir = new Vector2(Mathf.Cos(gustAngle), Mathf.Sin(gustAngle));
            gust01 = Mathf.Clamp01(gustEnv);
            strength = Mathf.Clamp01(g.BaseLean * 0.60f + g.GustStr * gust01);
        }

        private void Awake()
        {
            EnsureResources();
        }

        private void LateUpdate()
        {
            if (!_configured) return;
            float dt = Time.deltaTime;
            if (dt <= 0f) return;
            dt = Mathf.Min(dt, 0.05f);

            Vector3 focus = ComputeFocusWorldPos();
            UpdateSimulation(dt, focus, DaylightFactor);
            SubmitDraws();
        }

        /// <summary>推进一帧物理（也可供无 PlayMode 的离屏预览/自检手动调用，零 GC）。</summary>
        public void UpdateSimulation(float deltaTime, Vector3 focusWorldPos, float daylight01)
        {
            EnsureResources();
            if (deltaTime <= 0f) return;

            DaylightFactor = Mathf.Clamp01(daylight01);
            _simTime += deltaTime;
            _lastFocusPos = focusWorldPos;
            _groundResampleTimer += deltaTime;

            // 每帧顶部仅查询 1 次全局风场参数（消除原每帧 700+ 次 Shader.GetGlobalVector）
            CachedWindGlobals windG = ReadWindGlobals();

            bool jumpFar = false;
            if (!_seeded)
            {
                SeedAllAround(focusWorldPos, in windG);
                _seeded = true;
            }
            else if (EnableTumbleweeds && TumbleweedCount > 0 && _tumbleweeds != null && _tumbleweeds.Length > 0 && _tumbleweeds[0].Active &&
                     (_tumbleweeds[0].Pos - focusWorldPos).sqrMagnitude > 140f * 140f)
            {
                jumpFar = true;
            }
            if (jumpFar)
            {
                SeedAllAround(focusWorldPos, in windG);
            }

            bool resampleGround = _groundResampleTimer >= 0.35f;
            if (resampleGround)
            {
                _groundResampleTimer = 0f;
            }

            if (EnableLeaves && LeafCount > 0)
            {
                UpdateLeaves(deltaTime, focusWorldPos, resampleGround, in windG);
            }
            if (EnableTumbleweeds && TumbleweedCount > 0)
            {
                UpdateTumbleweeds(deltaTime, focusWorldPos, in windG);
            }
            if (EnableFluff && FluffCount > 0)
            {
                UpdateFluff(deltaTime, focusWorldPos, resampleGround, in windG);
            }
        }

        /// <summary>提交本帧全部 GPU Instanced 绘制批次（无 ShadowCaster，兼容 URP Forward+）。</summary>
        public void SubmitDraws()
        {
            if (!_resourcesReady) return;
            Camera targetCam = _cameraTransform != null ? _cameraTransform.GetComponent<Camera>() : null;

            if (EnableLeaves && _leafMesh != null && _leafMats != null)
            {
                for (int b = 0; b < LeafColorBuckets; b++)
                {
                    int n = _leafBucketCounts[b];
                    if (n <= 0 || _leafMats[b] == null) continue;
                    Graphics.DrawMeshInstanced(
                        _leafMesh, 0, _leafMats[b], _leafMatrices[b], n,
                        null, ShadowCastingMode.Off, false, 0, targetCam);
                }
            }

            if (EnableTumbleweeds && _activeTumbleweedMesh != null && _tumbleweedMat != null)
            {
                int n = 0;
                int cap = Mathf.Min(TumbleweedCount, MaxTumbleweedCapacity);
                for (int i = 0; i < cap; i++)
                {
                    if (!_tumbleweeds[i].Active) continue;
                    ref TumbleweedState tw = ref _tumbleweeds[i];
                    float fadeIn = Mathf.Clamp01(tw.Age * 1.4f);
                    float fadeOut = Mathf.Clamp01((tw.Life - tw.Age) * 1.2f);
                    float s = tw.Radius * 2.0f * Mathf.Min(fadeIn, fadeOut);
                    if (s < 0.05f) continue;
                    _tumbleweedMatrices[n++] = Matrix4x4.TRS(tw.Pos + _originOffset, tw.Rot, new Vector3(s, s, s));
                }
                if (n > 0)
                {
                    Graphics.DrawMeshInstanced(
                        _activeTumbleweedMesh, 0, _tumbleweedMat, _tumbleweedMatrices, n,
                        null, ShadowCastingMode.Off, false, 0, targetCam);
                }
            }

            if (EnableFluff && _fluffMesh != null && _fluffMats != null && DaylightFactor > 0.06f)
            {
                if (_fluffMpb == null) _fluffMpb = new MaterialPropertyBlock();
                float alphaScale = Mathf.Lerp(0.10f, 1.0f, DaylightFactor);
                for (int b = 0; b < FluffColorBuckets; b++)
                {
                    int n = _fluffBucketCounts[b];
                    if (n <= 0 || _fluffMats[b] == null) continue;
                    Color c = FluffBucketColors[b];
                    c.a *= alphaScale;
                    _fluffMpb.Clear();
                    _fluffMpb.SetColor(PropBaseColor, c);
                    _fluffMpb.SetColor(PropColor, c);
                    Graphics.DrawMeshInstanced(
                        _fluffMesh, 0, _fluffMats[b], _fluffMatrices[b], n,
                        _fluffMpb, ShadowCastingMode.Off, false, 0, targetCam);
                }
            }
        }

        private void EnsureResources()
        {
            if (_resourcesReady) return;
            _resourcesReady = true;

            _leaves = new LeafState[MaxLeafCapacity];
            _tumbleweeds = new TumbleweedState[MaxTumbleweedCapacity];
            _fluffs = new FluffState[MaxFluffCapacity];

            for (int b = 0; b < LeafColorBuckets; b++) _leafMatrices[b] = new Matrix4x4[MaxLeafCapacity];
            for (int b = 0; b < FluffColorBuckets; b++) _fluffMatrices[b] = new Matrix4x4[MaxFluffCapacity];

            _leafMesh = BuildCurvedLeafMesh();
            _proceduralTumbleweedMesh = BuildProceduralTumbleweedMesh();
            _activeTumbleweedMesh = _proceduralTumbleweedMesh;
            _fluffMesh = BuildFluffQuadMesh();

            Shader litShader = Shader.Find("Universal Render Pipeline/Lit")
                               ?? Shader.Find("Standard");
            Shader unlitTransparent = Shader.Find("Universal Render Pipeline/Unlit")
                                      ?? Shader.Find("Universal Render Pipeline/Particles/Unlit")
                                      ?? Shader.Find("Sprites/Default");

            _leafMats = new Material[LeafColorBuckets];
            for (int b = 0; b < LeafColorBuckets; b++)
            {
                if (litShader == null) break;
                var m = new Material(litShader)
                {
                    name = $"TerrainV6_WindLeafMat_{b}",
                    enableInstancing = true,
                    hideFlags = HideFlags.DontSave,
                };
                if (m.HasProperty(PropBaseColor)) m.SetColor(PropBaseColor, LeafBucketColors[b]);
                if (m.HasProperty(PropColor)) m.SetColor(PropColor, LeafBucketColors[b]);
                if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", b == 3 ? 0.18f : 0.28f);
                if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
                if (m.HasProperty("_Cull")) m.SetFloat("_Cull", 0f); // 双面飘落叶片
                _leafMats[b] = m;
            }

            if (litShader != null)
            {
                _tumbleweedMat = new Material(litShader)
                {
                    name = "TerrainV6_WindTumbleweedMat",
                    enableInstancing = true,
                    hideFlags = HideFlags.DontSave,
                };
                Color dryStraw = new Color(0.54f, 0.44f, 0.28f, 1f);
                if (_tumbleweedMat.HasProperty(PropBaseColor)) _tumbleweedMat.SetColor(PropBaseColor, dryStraw);
                if (_tumbleweedMat.HasProperty(PropColor)) _tumbleweedMat.SetColor(PropColor, dryStraw);
                if (_tumbleweedMat.HasProperty("_Smoothness")) _tumbleweedMat.SetFloat("_Smoothness", 0.08f);
                if (_tumbleweedMat.HasProperty("_Metallic")) _tumbleweedMat.SetFloat("_Metallic", 0f);
                if (_tumbleweedMat.HasProperty("_Cull")) _tumbleweedMat.SetFloat("_Cull", 0f);
            }

            _fluffMats = new Material[FluffColorBuckets];
            _fluffMpb = new MaterialPropertyBlock();
            for (int b = 0; b < FluffColorBuckets; b++)
            {
                if (unlitTransparent == null) break;
                var m = new Material(unlitTransparent)
                {
                    name = $"TerrainV6_WindFluffMat_{b}",
                    enableInstancing = true,
                    hideFlags = HideFlags.DontSave,
                };
                if (m.HasProperty(PropBaseColor)) m.SetColor(PropBaseColor, FluffBucketColors[b]);
                if (m.HasProperty(PropColor)) m.SetColor(PropColor, FluffBucketColors[b]);
                if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
                if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);
                if (m.HasProperty("_ZWrite")) m.SetFloat("_ZWrite", 0f);
                if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_Cull")) m.SetFloat("_Cull", 0f);
                m.SetOverrideTag("RenderType", "Transparent");
                m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                m.renderQueue = 3015;
                _fluffMats[b] = m;
            }
        }

        private void SeedAllAround(Vector3 focus, in CachedWindGlobals windG)
        {
            for (int i = 0; i < MaxLeafCapacity; i++) RespawnLeaf(ref _leaves[i], focus, randomAge: true, in windG);
            for (int i = 0; i < MaxTumbleweedCapacity; i++) RespawnTumbleweed(ref _tumbleweeds[i], focus, randomAge: true, in windG);
            for (int i = 0; i < MaxFluffCapacity; i++) RespawnFluff(ref _fluffs[i], focus, randomAge: true, in windG);
        }

        private void UpdateLeaves(float dt, Vector3 focus, bool resampleGround, in CachedWindGlobals windG)
        {
            for (int b = 0; b < LeafColorBuckets; b++) _leafBucketCounts[b] = 0;
            int count = Mathf.Min(LeafCount, MaxLeafCapacity);
            const float halfSpan = 42f;
            _leafSliceFrame = (_leafSliceFrame + 1) & 3;

            for (int i = 0; i < count; i++)
            {
                ref LeafState lf = ref _leaves[i];
                lf.Age += dt;
                bool respawned = false;
                if (lf.Age >= lf.Life)
                {
                    RespawnLeaf(ref lf, focus, randomAge: false, in windG);
                    respawned = true;
                }

                // 4 帧轮询分片更新飘叶风向（每帧仅重算 1/4 叶子，其余平滑复用上帧风向/阵风）
                if (respawned || (i & 3) == _leafSliceFrame)
                {
                    EvaluateWindAtCached(in windG, new Vector2(lf.Pos.x, lf.Pos.z), _simTime, out lf.WindDir, out lf.Gust01, out lf.WindStr);
                }
                Vector2 wDir = lf.WindDir;
                float gust01 = lf.Gust01;
                float wStr = lf.WindStr;
                float horzSpeed = (1.6f + 4.8f * wStr + 2.5f * gust01) * WindSpeedMultiplier;
                float flutterX = Mathf.Sin(_simTime * 3.1f + lf.Phase) * 0.9f;
                float flutterZ = Mathf.Cos(_simTime * 2.6f + lf.Phase * 1.3f) * 0.9f;
                float liftY = (gust01 * 0.85f - 0.15f) + Mathf.Sin(_simTime * 2.3f + lf.Phase) * 0.35f;

                lf.Pos.x += (wDir.x * horzSpeed + flutterX) * dt;
                lf.Pos.z += (wDir.y * horzSpeed + flutterZ) * dt;
                lf.Pos.y += (lf.VelY + liftY) * dt;

                if (lf.Pos.x < focus.x - halfSpan || lf.Pos.x > focus.x + halfSpan ||
                    lf.Pos.z < focus.z - halfSpan || lf.Pos.z > focus.z + halfSpan)
                {
                    RespawnLeaf(ref lf, focus, randomAge: false, in windG);
                    wDir = lf.WindDir;
                }

                if (!lf.HasGround || resampleGround)
                {
                    lf.GroundY = SampleGroundY(lf.Pos.x, lf.Pos.z);
                    lf.HasGround = true;
                }

                float heightAbove = lf.Pos.y - lf.GroundY;
                if (heightAbove <= 0.04f)
                {
                    RespawnLeaf(ref lf, focus, randomAge: false, in windG);
                    wDir = lf.WindDir;
                    heightAbove = Mathf.Max(0.2f, lf.Pos.y - lf.GroundY);
                }

                float fadeIn = Mathf.Clamp01(lf.Age * 2.0f);
                float fadeOutLife = Mathf.Clamp01((lf.Life - lf.Age) * 1.6f);
                float fadeGround = Mathf.Clamp01((heightAbove - 0.04f) * 1.8f);
                float visScale = lf.Scale * Mathf.Min(fadeIn, Mathf.Min(fadeOutLife, fadeGround));
                if (visScale < 0.01f) continue;

                float pitch = _simTime * lf.SpinSpeed * 65f + lf.Phase * 57f;
                float yaw = Mathf.Atan2(wDir.x, wDir.y) * Mathf.Rad2Deg + Mathf.Sin(_simTime * 2.4f + lf.Phase) * 48f;
                float roll = Mathf.Cos(_simTime * 3.7f + lf.Phase) * 65f;
                Quaternion rot = Quaternion.Euler(pitch, yaw, roll);

                int b = lf.Bucket;
                int dst = _leafBucketCounts[b];
                if (dst < MaxLeafCapacity)
                {
                    _leafMatrices[b][dst] = Matrix4x4.TRS(lf.Pos + _originOffset, rot, new Vector3(visScale, visScale * 0.65f, visScale));
                    _leafBucketCounts[b] = dst + 1;
                }
            }
        }

        private void UpdateTumbleweeds(float dt, Vector3 focus, in CachedWindGlobals windG)
        {
            int count = Mathf.Min(TumbleweedCount, MaxTumbleweedCapacity);
            const float cullSpan = 68f;

            for (int i = 0; i < count; i++)
            {
                ref TumbleweedState tw = ref _tumbleweeds[i];
                if (!tw.Active)
                {
                    RespawnTumbleweed(ref tw, focus, randomAge: false, in windG);
                    if (!tw.Active) continue;
                }

                tw.Age += dt;
                if (tw.Age >= tw.Life ||
                    Mathf.Abs(tw.Pos.x - focus.x) > cullSpan ||
                    Mathf.Abs(tw.Pos.z - focus.z) > cullSpan)
                {
                    RespawnTumbleweed(ref tw, focus, randomAge: false, in windG);
                    continue;
                }

                EvaluateWindAtCached(in windG, new Vector2(tw.Pos.x, tw.Pos.z), _simTime, out Vector2 wDir, out float gust01, out float wStr);
                float rollSpeed = (0.7f + 3.6f * wStr + 2.4f * gust01) * WindSpeedMultiplier;
                float moveDist = rollSpeed * dt;

                float nx = tw.Pos.x + wDir.x * moveDist;
                float nz = tw.Pos.z + wDir.y * moveDist;
                SampleGroundFull(nx, nz, out float groundY, out float waterDepth, out float slopeGrade);

                // 遇水消散，自动重生到上风处干草坪
                if (waterDepth > 0.04f || slopeGrade > 0.92f)
                {
                    RespawnTumbleweed(ref tw, focus, randomAge: false, in windG);
                    continue;
                }

                tw.HopPhase += dt * (2.6f + gust01 * 4.2f);
                float bounce = Mathf.Abs(Mathf.Sin(tw.HopPhase)) * tw.HopAmp * (0.18f + 0.82f * gust01);
                tw.Pos.x = nx;
                tw.Pos.z = nz;
                tw.Pos.y = groundY + tw.Radius * 0.86f + bounce;

                float angleDeg = (moveDist / Mathf.Max(0.18f, tw.Radius)) * Mathf.Rad2Deg;
                Vector3 rollAxis = new Vector3(wDir.y, 0f, -wDir.x); // Cross(up, dir)
                if (rollAxis.sqrMagnitude > 1e-4f)
                {
                    tw.Rot = Quaternion.AngleAxis(angleDeg, rollAxis.normalized) * tw.Rot;
                }
            }
        }

        private void UpdateFluff(float dt, Vector3 focus, bool resampleGround, in CachedWindGlobals windG)
        {
            for (int b = 0; b < FluffColorBuckets; b++) _fluffBucketCounts[b] = 0;
            int count = Mathf.Min(FluffCount, MaxFluffCapacity);
            const float halfSpan = 46f;
            Quaternion camRot = _cameraTransform != null ? _cameraTransform.rotation : Quaternion.identity;

            for (int i = 0; i < count; i++)
            {
                ref FluffState fl = ref _fluffs[i];
                fl.Age += dt;
                if (fl.Age >= fl.Life)
                {
                    RespawnFluff(ref fl, focus, randomAge: false, in windG);
                }

                EvaluateWindAtCached(in windG, new Vector2(fl.Pos.x, fl.Pos.z), _simTime, out Vector2 wDir, out float gust01, out float wStr);
                float speed = (0.9f + 2.8f * wStr + 1.6f * gust01) * WindSpeedMultiplier * fl.FloatSpeed;
                fl.Pos.x += (wDir.x * speed + Mathf.Sin(_simTime * 1.4f + fl.Phase) * 0.28f) * dt;
                fl.Pos.z += (wDir.y * speed + Mathf.Cos(_simTime * 1.1f + fl.Phase) * 0.28f) * dt;
                fl.Pos.y += (Mathf.Sin(_simTime * 1.25f + fl.Phase * 1.7f) * 0.24f + gust01 * 0.14f) * dt;

                if (fl.Pos.x < focus.x - halfSpan || fl.Pos.x > focus.x + halfSpan ||
                    fl.Pos.z < focus.z - halfSpan || fl.Pos.z > focus.z + halfSpan)
                {
                    RespawnFluff(ref fl, focus, randomAge: false, in windG);
                }

                if (resampleGround)
                {
                    fl.GroundY = SampleGroundY(fl.Pos.x, fl.Pos.z);
                }
                if (fl.Pos.y < fl.GroundY + 0.35f) fl.Pos.y = fl.GroundY + 0.35f;
                if (fl.Pos.y > fl.GroundY + 9.5f) fl.Pos.y = fl.GroundY + 9.5f;

                float fadeIn = Mathf.Clamp01(fl.Age * 0.8f);
                float fadeOut = Mathf.Clamp01((fl.Life - fl.Age) * 0.8f);
                float s = fl.Scale * Mathf.Min(fadeIn, fadeOut);
                if (s < 0.01f) continue;

                int b = fl.Bucket;
                int dst = _fluffBucketCounts[b];
                if (dst < MaxFluffCapacity)
                {
                    _fluffMatrices[b][dst] = Matrix4x4.TRS(fl.Pos + _originOffset, camRot, new Vector3(s, s, 1f));
                    _fluffBucketCounts[b] = dst + 1;
                }
            }
        }

        private void RespawnLeaf(ref LeafState lf, Vector3 focus, bool randomAge, in CachedWindGlobals windG)
        {
            EvaluateWindAtCached(in windG, new Vector2(focus.x, focus.z), _simTime, out Vector2 wDir, out float gust01, out float wStr);
            float spreadX = (NextFloat01() - 0.5f) * 76f;
            float spreadZ = (NextFloat01() - 0.5f) * 76f;
            // 非初始时略偏向迎风侧刷新，形成连绵吹过的视觉流
            float upwindBias = randomAge ? 0f : -NextFloatRange(10f, 32f);
            float x = focus.x + spreadX + wDir.x * upwindBias;
            float z = focus.z + spreadZ + wDir.y * upwindBias;
            float gy = SampleGroundY(x, z);

            lf.Pos = new Vector3(x, gy + NextFloatRange(2.4f, 11.5f), z);
            lf.WindDir = wDir;
            lf.Gust01 = gust01;
            lf.WindStr = wStr;
            lf.GroundY = gy;
            lf.HasGround = true;
            lf.VelY = -NextFloatRange(0.45f, 1.05f);
            lf.Life = NextFloatRange(4.8f, 9.5f);
            lf.Age = randomAge ? NextFloatRange(0f, lf.Life * 0.85f) : 0f;
            lf.Scale = NextFloatRange(0.11f, 0.21f);
            lf.Phase = NextFloatRange(0f, 6.28318f);
            lf.SpinSpeed = NextFloatRange(1.4f, 3.6f);

            float r = NextFloat01();
            lf.Bucket = r < 0.36f ? (byte)0 : (r < 0.66f ? (byte)1 : (r < 0.84f ? (byte)2 : (byte)3));
        }

        private void RespawnTumbleweed(ref TumbleweedState tw, Vector3 focus, bool randomAge, in CachedWindGlobals windG)
        {
            EvaluateWindAtCached(in windG, new Vector2(focus.x, focus.z), _simTime, out Vector2 wDir, out _, out _);
            Vector2 perp = new Vector2(-wDir.y, wDir.x);

            for (int attempt = 0; attempt < 8; attempt++)
            {
                float back = randomAge ? NextFloatRange(-42f, 42f) : -NextFloatRange(26f, 54f);
                float side = NextFloatRange(-44f, 44f);
                float x = focus.x + wDir.x * back + perp.x * side;
                float z = focus.z + wDir.y * back + perp.y * side;
                SampleGroundFull(x, z, out float gy, out float waterDepth, out float slopeGrade);
                if (waterDepth > -0.08f || slopeGrade > 0.72f) continue;

                tw.Radius = NextFloatRange(0.28f, 0.56f);
                tw.Pos = new Vector3(x, gy + tw.Radius * 0.86f, z);
                tw.Rot = Quaternion.Euler(NextFloatRange(0f, 360f), NextFloatRange(0f, 360f), NextFloatRange(0f, 360f));
                tw.Life = NextFloatRange(12f, 24f);
                tw.Age = randomAge ? NextFloatRange(0f, tw.Life * 0.7f) : 0f;
                tw.HopPhase = NextFloatRange(0f, 6.28318f);
                tw.HopAmp = NextFloatRange(0.18f, 0.52f);
                tw.Seed = NextFloat01();
                tw.Active = true;
                return;
            }
            tw.Active = false;
        }

        private void RespawnFluff(ref FluffState fl, Vector3 focus, bool randomAge, in CachedWindGlobals windG)
        {
            EvaluateWindAtCached(in windG, new Vector2(focus.x, focus.z), _simTime, out Vector2 wDir, out _, out _);
            float upwindBias = randomAge ? 0f : -NextFloatRange(8f, 28f);
            float x = focus.x + (NextFloat01() - 0.5f) * 84f + wDir.x * upwindBias;
            float z = focus.z + (NextFloat01() - 0.5f) * 84f + wDir.y * upwindBias;
            float gy = SampleGroundY(x, z);

            fl.Pos = new Vector3(x, gy + NextFloatRange(0.7f, 6.8f), z);
            fl.GroundY = gy;
            fl.Life = NextFloatRange(5.5f, 10.5f);
            fl.Age = randomAge ? NextFloatRange(0f, fl.Life * 0.85f) : 0f;
            fl.Scale = NextFloatRange(0.08f, 0.16f);
            fl.Phase = NextFloatRange(0f, 6.28318f);
            fl.FloatSpeed = NextFloatRange(0.72f, 1.32f);
            fl.Bucket = NextFloat01() < 0.65f ? (byte)0 : (byte)1;
        }

        private Vector3 ComputeFocusWorldPos()
        {
            if (_cameraTransform == null) return _lastFocusPos;
            Vector3 origin = _cameraTransform.position - _originOffset;
            Vector3 fwd = _cameraTransform.forward;
            if (fwd.y < -0.05f)
            {
                float estY = SampleGroundY(origin.x, origin.z);
                float dist = Mathf.Clamp((estY - origin.y) / fwd.y, 6f, 68f);
                return origin + fwd * dist;
            }
            Vector3 flatFwd = Vector3.ProjectOnPlane(fwd, Vector3.up);
            if (flatFwd.sqrMagnitude > 1e-4f) flatFwd.Normalize();
            return origin + flatFwd * 28f;
        }

        private float SampleGroundY(float wx, float wz)
        {
            if (_source == null || _source.Plan == null || !_source.Plan.IsCreated) return _lastFocusPos.y;
            return TerrainV6ContinuousField.SampleHeight(_source.Plan, wx, wz);
        }

        private void SampleGroundFull(float wx, float wz, out float y, out float waterDepth, out float slopeGrade)
        {
            if (_source == null || _source.Plan == null || !_source.Plan.IsCreated)
            {
                y = _lastFocusPos.y;
                waterDepth = -1f;
                slopeGrade = 0f;
                return;
            }
            ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(_source.Plan, wx, wz);
            y = s.Height;
            waterDepth = s.WaterDepth;
            slopeGrade = s.SlopeGrade;
        }

        private static Mesh TryResolveEcoTumbleweedMesh(PlanetEcoPackV6 ecoPack)
        {
            if (ecoPack == null) return null;
            if (!_tumbleweedFieldChecked)
            {
                _tumbleweedFieldChecked = true;
                _tumbleweedMeshField = typeof(PlanetEcoPackV6).GetField(
                    "AmbientTumbleweed",
                    BindingFlags.Public | BindingFlags.Instance);
            }
            if (_tumbleweedMeshField == null) return null;
            object val = _tumbleweedMeshField.GetValue(ecoPack);
            if (val is Mesh m && m != null) return m;
            if (val is GameObject go && go != null)
            {
                MeshFilter mf = go.GetComponentInChildren<MeshFilter>();
                if (mf != null && mf.sharedMesh != null) return mf.sharedMesh;
            }
            return null;
        }

        private static Mesh BuildCurvedLeafMesh()
        {
            // 轻量微弓形菱形叶/花瓣（4 三角面），受光自然立体不呆板
            var m = new Mesh { name = "TerrainV6_CurvedLeafMesh", hideFlags = HideFlags.DontSave };
            m.vertices = new[]
            {
                new Vector3(0f, 0f, -0.5f),      // 叶柄
                new Vector3(-0.32f, 0.08f, 0f),  // 左缘
                new Vector3(0.32f, 0.08f, 0f),   // 右缘
                new Vector3(0f, -0.05f, 0.52f),  // 叶尖
                new Vector3(0f, 0.12f, 0.02f),   // 中肋拱顶
            };
            m.triangles = new[]
            {
                0, 4, 1,
                0, 2, 4,
                4, 3, 1,
                4, 2, 3,
            };
            m.RecalculateNormals();
            m.bounds = new Bounds(Vector3.zero, Vector3.one);
            return m;
        }

        private static Mesh BuildFluffQuadMesh()
        {
            var m = new Mesh { name = "TerrainV6_FluffQuadMesh", hideFlags = HideFlags.DontSave };
            m.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(0.5f, -0.5f, 0f),
                new Vector3(0.5f, 0.5f, 0f),
                new Vector3(-0.5f, 0.5f, 0f),
            };
            m.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f),
            };
            m.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            m.RecalculateNormals();
            m.bounds = new Bounds(Vector3.zero, Vector3.one);
            return m;
        }

        private static Mesh BuildProceduralTumbleweedMesh()
        {
            // 交叉细枝蓬松风滚草球（绝非实心球！6 组歪斜有机细枝环）
            var verts = new List<Vector3>(192);
            var tris = new List<int>(384);
            const int rings = 7;
            const int segs = 10;
            const float halfRibbon = 0.036f;

            for (int r = 0; r < rings; r++)
            {
                Quaternion orient = Quaternion.Euler(r * 43f + 17f, r * 67f, r * 29f + 11f);
                float baseRad = 0.42f + ((r % 3) - 1) * 0.06f;
                int startIdx = verts.Count;

                for (int s = 0; s <= segs; s++)
                {
                    float a = (s / (float)segs) * Mathf.PI * 2f;
                    float wob = Mathf.Sin(a * 3f + r * 1.9f) * 0.055f;
                    float rad = baseRad + wob;
                    Vector3 p = new Vector3(Mathf.Cos(a) * rad, Mathf.Sin(a) * rad * 0.92f, Mathf.Sin(a * 2f + r) * 0.09f);
                    Vector3 side = new Vector3(Mathf.Sin(a * 2f) * 0.35f, 0.15f, 1f).normalized * halfRibbon;
                    verts.Add(orient * (p - side));
                    verts.Add(orient * (p + side));
                }

                for (int s = 0; s < segs; s++)
                {
                    int i0 = startIdx + s * 2;
                    tris.Add(i0);
                    tris.Add(i0 + 2);
                    tris.Add(i0 + 1);
                    tris.Add(i0 + 1);
                    tris.Add(i0 + 2);
                    tris.Add(i0 + 3);
                }
            }

            var m = new Mesh { name = "TerrainV6_ProceduralTumbleweedMesh", hideFlags = HideFlags.DontSave };
            m.SetVertices(verts);
            m.SetTriangles(tris, 0);
            m.RecalculateNormals();
            m.bounds = new Bounds(Vector3.zero, Vector3.one * 1.2f);
            return m;
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(0.0001f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        private static float GrassDetValueNoise3D(float x, float y, float z, int seed)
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

            float c000 = GrassDetCellHash3D(ix, iy, iz, seed);
            float c100 = GrassDetCellHash3D(ix + 1, iy, iz, seed);
            float c010 = GrassDetCellHash3D(ix, iy + 1, iz, seed);
            float c110 = GrassDetCellHash3D(ix + 1, iy + 1, iz, seed);
            float c001 = GrassDetCellHash3D(ix, iy, iz + 1, seed);
            float c101 = GrassDetCellHash3D(ix + 1, iy, iz + 1, seed);
            float c011 = GrassDetCellHash3D(ix, iy + 1, iz + 1, seed);
            float c111 = GrassDetCellHash3D(ix + 1, iy + 1, iz + 1, seed);

            float x00 = Mathf.Lerp(c000, c100, ux);
            float x10 = Mathf.Lerp(c010, c110, ux);
            float x01 = Mathf.Lerp(c001, c101, ux);
            float x11 = Mathf.Lerp(c011, c111, ux);
            return Mathf.Lerp(Mathf.Lerp(x00, x10, uy), Mathf.Lerp(x01, x11, uy), uz);
        }

        private static float GrassDetCellHash3D(int x, int y, int z, int seed)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)z * 1597334677u + (uint)seed * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0x00FFFFFFu) * (1.0f / 16777215.0f);
            }
        }

        private float NextFloat01()
        {
            unchecked
            {
                uint x = _rngState;
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                _rngState = x;
                return (x & 0x00FFFFFFu) / 16777216f;
            }
        }

        private float NextFloatRange(float min, float max) => min + (max - min) * NextFloat01();

        private void OnDestroy()
        {
            SafeDestroy(_leafMesh);
            SafeDestroy(_proceduralTumbleweedMesh);
            SafeDestroy(_fluffMesh);
            if (_leafMats != null)
            {
                for (int i = 0; i < _leafMats.Length; i++) SafeDestroy(_leafMats[i]);
                _leafMats = null;
            }
            SafeDestroy(_tumbleweedMat);
            if (_fluffMats != null)
            {
                for (int i = 0; i < _fluffMats.Length; i++) SafeDestroy(_fluffMats[i]);
                _fluffMats = null;
            }
            _resourcesReady = false;
        }

        private static void SafeDestroy(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) Destroy(obj);
            else DestroyImmediate(obj);
        }
    }
}
