using System;
using System.Collections.Generic;
using BinGames.TerrainVisual;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Campaign.Regions;
using GameLogic.Core;
using GameLogic.View;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameLogic.Campaign.WorldSim
{
    /// <summary>
    /// FG0-ARCH-01（FGR-ARC-002“只渲染镜头附近的区块，其余区块不生成表现对象”；DEBT-FG0ARCH05-02 普通视角地貌）：星球表面的表现层。
    ///
    /// - **地貌**：普通视角也显示镜头附近区块的地形（悬崖 / 水源 / 矿脉 / 污染 / 迷雾），复用 FG0-ARCH-05 的按区块贴图
    ///   （<see cref="WorldTerrainOverlay"/>：Burst 工作线程画、没生成好显示“生成中”占位），比建造模式的叠加层更淡、放在建筑下面；
    ///   建造模式打开时让位给建造叠加层（不叠两层）。窗口只覆盖 world.view_radius_chunks，镜头以外的区块没有表现对象。
    /// - **行进中的队伍**：每支队伍一个标记（菱形 + 立柱，形状区分、不只靠颜色），只在镜头窗口附近显示；位置只读
    ///   <see cref="WorldTransitSystem"/> 的正式数据（IC-REQ-010：表现层不另算一套）。
    /// - 流式加载（<see cref="HomeGridService.Streamer"/>）跟随镜头焦点，只在观察星球表面时驱动。
    /// 美术是占位（B22）：地貌是地形图层色块、突袭是标记柱，关注点条的提示里写明。每帧开销 O(贴图块 + 队伍数)。
    /// </summary>
    public static class WorldPlanetView
    {
        private static GameObject _root;
        private static GameObject _poolRoot;
        private static GameObject _terrainRoot;
        private static WorldTerrainOverlay _terrain;
        private static readonly Dictionary<string, GameObject> Markers = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static readonly Dictionary<string, TransitGroupState> MarkerRaidState = new Dictionary<string, TransitGroupState>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Renderer[]> MarkerRenderers = new Dictionary<string, Renderer[]>(StringComparer.Ordinal);
        private struct MarkerGroundCacheEntry
        {
            public float X;
            public float Y;
            public float GroundY;
            public bool GenV6;
        }
        private static readonly Dictionary<string, MarkerGroundCacheEntry> MarkerGroundCache = new Dictionary<string, MarkerGroundCacheEntry>(StringComparer.Ordinal);
        /// <summary>独立存储标记的逻辑 2D 坐标（防止真球模式下 SmoothPatrol 从已投影 Transform 反读造成二次内吸）。</summary>
        private static readonly Dictionary<string, Vector2> MarkerLogicalPos = new Dictionary<string, Vector2>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> AnchorMarkerIds = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly List<string> GoneScratch = new List<string>(4);
        private static readonly List<Renderer> RendererScratch = new List<Renderer>(4);
        private static readonly List<Collider> ColliderScratch = new List<Collider>(4);
        private static readonly HashSet<string> LiveScratch = new HashSet<string>(StringComparer.Ordinal);
        private static Material _raidMaterial;
        private static Material _arrivedMaterial;
        private static Material _outpostMaterial;
        private static Material _patrolMaterial;
        private static Material _relicMaterial;
        private static Material _relicDoneMaterial;
        private static Material _cacheMaterial;
        private static Material _terminalMaterial;
        private static Material _decoyTellMaterial;
        private static Material _anchorMaterial;
        private static Material _gateMaterial;
        private static Material _protectMaterial;
        private static Material _decoyScorchMaterial;
        private static Texture2D _decoyScorchTexture;
        private static Material _protectRingMaterial;
        private static Texture2D _protectRingTexture;
        private static Material _patrolRingMaterial;
        private static MaterialPropertyBlock _doneMpb;
        private static bool _placeholderLogged;
        private static TerrainProfile _pcgProfile;
        private static int _pcgLoadEpoch;

        // 正式 3D 地标 Prefab 单例缓存、异步加载防泄漏与轻量对象池（按 Key 成对卸载）
        private static readonly Dictionary<string, GameObject> MarkerPrefabCache = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static readonly HashSet<string> OwnedYooMarkerPrefabs = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> MarkerPrefabInFlight = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> MarkerPrefabFailed = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> MarkerPendingKey = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> MarkerAttachedKey = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Stack<GameObject>> MarkerModelPool = new Dictionary<string, Stack<GameObject>>(StringComparer.Ordinal);
        private static readonly Dictionary<GameObject, string> ModelPoolKey = new Dictionary<GameObject, string>();
        private static readonly List<Transform> ChildrenScratch = new List<Transform>(8);

        /// <summary>编辑模式采集/专项自检专用 Prefab 解析钩子（默认 null，仅用于绕开未初始化的 YooAsset）。</summary>
        public static Func<string, GameObject> EditorPrefabResolver;

        private const string PrefabRelic = "env_prop_relic_base";
        private const string PrefabCache = "env_prop_resource_cache_base";
        private const string PrefabTerminal = "env_prop_data_terminal_base";
        private const string PrefabDecoyTerminal = "enm_neutral_decoy_terminal_base";
        private const string PrefabAntiAirSite = "env_prop_antiair_site_base";
        private const string PrefabAnchorGate = "env_landmark_foundry_armored_gate_base";
        private const string PrefabAnchorCore = "env_landmark_foundry_blast_furnace_base";
        private const string PrefabAnchorFallback = "env_landmark_foundry_bunker_base";
        private const string PrefabAnchorEntryPad = "env_prop_slab_steel_base";
        private const string PrefabRelayEntrance = "env_landmark_silent_relay_entrance_base";
        private const string PrefabDataCenterEntrance = "env_landmark_overclocked_datacenter_entrance_base";

        // GenV6 正式战役 3D URP 独立渲染器挂载（受 TerrainV6CampaignBridge.EnableGenV6VisualInCampaign 控制）
        private static GameObject _genV6Root;
        private static GameObject _genV6OrbitRoot;
        private static GameObject _genV6VolumeGo;
        private static UnityEngine.Rendering.Volume _genV6Volume;
        private static UnityEngine.Rendering.VolumeProfile _genV6VolumeAsset;
        private static UnityEngine.Rendering.VolumeProfile _genV6VolumeRuntime;
        private static bool _genV6VolumeOwnedByYoo;
        private static bool _ecologyEventsHooked;
        private static bool _mismatchLogged;
        private static bool _orbitDragActive;
        private static Vector3 _orbitMouseDownPos;
        private static Vector3 _orbitLastMousePos;
        private static readonly Color OrbitalSpaceBgColor = new Color(0.012f, 0.020f, 0.045f, 1f);
        private static CameraClearFlags _genV6OrbitSavedClearFlags = CameraClearFlags.Skybox;
        private static Color _genV6OrbitSavedBgColor;
        private static bool _genV6OrbitHasSavedBgColor;
        private static bool _genV6OrbitHasSavedFog;
        private static bool _genV6OrbitSavedFogEnabled;
        private static float _genV6OrbitSavedFogDensity;
        private static float _genV6OrbitSavedFogStart;
        private static float _genV6OrbitSavedFogEnd;
        private static Color _genV6OrbitSavedFogColor;
        private static readonly int PropGlobalSilenceDesaturation = Shader.PropertyToID("_GlobalSilenceDesaturation");
        private static readonly int PropTerrainCurvatureParams = Shader.PropertyToID("_TerrainCurvatureParams");
        private static readonly int PropEcoTransitionFadeB = Shader.PropertyToID("_EcoTransitionFadeB");

        // 真 3D 球面星球轨道交互与参数（无缝替换旧假贴图轨道球与水平云盘）
        private const float OrbitEngageAglM = 650f;
        private const float OrbitExitAglM = 620f;
        private const float FogFadeStartAglM = 120f;
        private const float FogFadeEndAglM = 380f;
        private const float PresenterMaxAglM = 680f;
        private const int ExploredMaskSize = 256;
        private const float ExploredMaskHalfSpanM = 1200f;
        private static bool _sphereOrbitActive;
        private static Vector3 _sphereOrbitDir = Vector3.up;
        private static Vector3 _sphereOrbitRight = Vector3.right;
        private static float _genV6SphereRadiusM = BinGames.Sim.TerrainGenV6.PlanetSphereMath.DefaultRadiusM;
        private static bool _genV6SphereBuilt;
        private static int _genV6SphereSeed;
        private static int _genV6SphereCoreX;
        private static int _genV6SphereCoreY;
        private static bool _genV6SphereWhiteTide;
        private static bool _genV6SphereFormalArt;
        private static BinGames.TerrainVisual.GenV6.PlanetArtPack _genV6SphereArtPackRef;
        private static float _genV6SphereBuiltRadiusM;
        private static Texture2D _exploredMaskTex;
        private static byte[] _exploredMaskBytes;
        private static int _exploredMaskRevision = -1;
        private static int _exploredMaskCenterX = int.MinValue;
        private static int _exploredMaskCenterZ = int.MinValue;

        // 契约 C：GM 实时覆写状态（不改动磁盘资产与配置表）
        private const int DefaultGenV6VisualRadiusChunks = 4;
        private static int? _gmViewRadiusOverride;
        private static bool? _gmGrassOverride;
        private static bool? _gmWaterInteractOverride;
        private static bool? _gmEcoPropsOverride;
        private static bool? _gmWindFxOverride;
        private static bool? _gmRoofsOverride;
        private static bool _gmWhiteboxMode;
        private static bool _savedWaterGlobalEnabledBeforeGm = true;
        private static bool _hasSavedWaterGlobalEnabledBeforeGm;
        private static bool _savedTrampleGlobalEnabledBeforeGm = true;
        private static bool _hasSavedTrampleGlobalEnabledBeforeGm;
        public static bool? GmRoofsVisibilityOverride => _gmRoofsOverride;

        private static GameLogic.Terrain.TerrainV6WorldPresenter _genV6Presenter;
        private static GameLogic.Terrain.TerrainV6ZoomLodController _genV6ZoomLod;
        private static GameLogic.Terrain.PlanetSphereQuadtreeTerrain _genV6SphereTerrain;
        private static GameLogic.Terrain.PlanetRealSphereAtmoCloudRig _genV6AtmoCloudRig;
        private static Camera _genV6OrbitFarClipCam;
        private static float _genV6OrbitSavedFarClip;
        private static float _genV6OrbitSavedNearClip;
        private static bool _genV6OrbitHasSavedFarClip;
        private static GameLogic.Terrain.TerrainV6CameraGrassStreamer _genV6GrassStreamer;
        private static GameLogic.Terrain.TerrainV6EcoPropStreamer _genV6EcoPropStreamer;
        private static BinGames.TerrainVisual.GenV6.PlanetEcoPackV6 _earthEcoPack;
        private static BinGames.TerrainVisual.GenV6.TerrainEcologyProfile _earthEcologyProfile;
        private static BinGames.TerrainVisual.GenV6.TerrainWaterProfile _earthWaterProfile;
        private static bool _earthEcoPackOwnedByYoo;
        private static bool _ecologyExtensionsConfigured;
        private static BinGames.TerrainVisual.GenV6.TerrainV6AmbientDust _ambientDust;
        private static BinGames.TerrainVisual.GenV6.PlanetArtPack _earthArtPack;
        private static readonly BinGames.Sim.Combat.TerrainInteractUnitSample[] InteractUnitsScratch = new BinGames.Sim.Combat.TerrainInteractUnitSample[32];
        private static readonly int PropGrassInteractWS = Shader.PropertyToID("_TerrainGrassInteractWS");
        private static int _genV6Seed;
        private static int _genV6CoreX;
        private static int _genV6CoreY;
        private static string _genV6SourceId;
        private static bool _genV6Logged;
        private static bool _suspendedForStrategicMap;
        private static bool _planetAssetsLoadDispatched;
        private static UniTask _taskPcgProfile;
        private static UniTask _taskArtPack;
        private static UniTask _taskEcoAssets;
        private static UniTask _taskRealisticVolume;

        private readonly struct SyncedObstacleKey : IEquatable<SyncedObstacleKey>
        {
            public readonly int LandmarkRev;
            public readonly int EcoRev;
            public readonly int FocusCx;
            public readonly int FocusCy;

            public SyncedObstacleKey(int landmarkRev, int ecoRev, int focusCx, int focusCy)
            {
                LandmarkRev = landmarkRev;
                EcoRev = ecoRev;
                FocusCx = focusCx;
                FocusCy = focusCy;
            }

            public bool Equals(SyncedObstacleKey other) =>
                LandmarkRev == other.LandmarkRev && EcoRev == other.EcoRev && FocusCx == other.FocusCx && FocusCy == other.FocusCy;
        }

        private static readonly Dictionary<Combat.CombatSite, SyncedObstacleKey> SyncedObstacleRevBySite = new Dictionary<Combat.CombatSite, SyncedObstacleKey>();
        private static readonly List<Combat.CombatSite> StaleObstacleSitesScratch = new List<Combat.CombatSite>();
        private static readonly List<GameLogic.Terrain.TerrainPropColliderCircle> EcoObstacleCirclesScratch = new List<GameLogic.Terrain.TerrainPropColliderCircle>(512);
        private static readonly List<Unity.Mathematics.float3> MergedObstacleCirclesScratch = new List<Unity.Mathematics.float3>(1536);
        private static readonly List<BinGames.Sim.TerrainGenV6.TerrainV6LandmarkCircleTemplate> LandmarkTemplateScratch = new List<BinGames.Sim.TerrainGenV6.TerrainV6LandmarkCircleTemplate>(32);
        private static GameLogic.Terrain.TerrainV6GridSource _lastInjectedTemplateSource;
        private static BinGames.TerrainVisual.GenV6.PlanetArtPack _lastInjectedTemplatePack;

        public static bool HasPendingMarkerPrefabs => MarkerPrefabInFlight.Count > 0;
        public static int PendingMarkerPrefabCount => MarkerPrefabInFlight.Count;

        /// <summary>
        /// 在创建 GenV6 渲染器与首圈区块前，预先异步加载地球正式美术包、生态包、水体配置与后处理 Volume，
        /// 消除“先按白盒建 81 块 → 1 秒后正式包到达再整窗清空重算”的二次卡顿与闪白盒。
        /// </summary>
        public static async UniTask PreloadPlanetVisualAssetsAsync(Action<int, int> onPackCompleted = null, float timeoutSeconds = 6f)
        {
            if (!Application.isPlaying || !GameLogic.Terrain.TerrainV6CampaignBridge.EnableGenV6VisualInCampaign)
            {
                onPackCompleted?.Invoke(4, 4);
                return;
            }

            EnsureRoot();
            StartPlanetVisualAssetLoadsIfNeeded();

            const int totalPacks = 4;
            int done = 0;
            onPackCompleted?.Invoke(0, totalPacks);

            async UniTask Track(UniTask task)
            {
                try
                {
                    await task;
                }
                catch (Exception)
                {
                    // 单包异常已在各加载器内部记录并降级，不阻断整体进场
                }
                finally
                {
                    done++;
                    onPackCompleted?.Invoke(done, totalPacks);
                }
            }

            UniTask allTask = UniTask.WhenAll(
                Track(_taskPcgProfile),
                Track(_taskArtPack),
                Track(_taskEcoAssets),
                Track(_taskRealisticVolume));

            if (timeoutSeconds > 0f)
            {
                await UniTask.WhenAny(allTask, UniTask.Delay(TimeSpan.FromSeconds(timeoutSeconds), ignoreTimeScale: true));
            }
            else
            {
                await allTask;
            }
        }

        /// <summary>只读查询当前镜头焦点周围核心近景圈（5×5=25 块）的 GenV6 区块就绪进度，供加载进度条平滑推进。</summary>
        public static bool GetInitialTerrainWarmupProgress(CampaignState state, GridCell focus, out int ready, out int target)
        {
            ready = 0;
            target = 0;
            if (!GameLogic.Terrain.TerrainV6CampaignBridge.EnableGenV6VisualInCampaign)
            {
                return true;
            }
            if (_genV6Presenter == null || _genV6Presenter.Context?.Source == null)
            {
                target = 25;
                return false;
            }

            int focusCx = BinGames.Sim.TerrainGenV6.TerrainV6Math.FloorDiv(focus.X, BinGames.Sim.TerrainGenV6.TerrainV6Const.ChunkSize);
            int focusCy = BinGames.Sim.TerrainGenV6.TerrainV6Math.FloorDiv(focus.Y, BinGames.Sim.TerrainGenV6.TerrainV6Const.ChunkSize);
            const int coreRadius = 2; // 中心 5×5 近景核心圈，覆盖开局 34m 视野全部可见区域
            var src = _genV6Presenter.Context.Source;
            for (int dy = -coreRadius; dy <= coreRadius; dy++)
            {
                for (int dx = -coreRadius; dx <= coreRadius; dx++)
                {
                    int cx = focusCx + dx;
                    int cy = focusCy + dy;
                    if (!src.ChunkExists(cx, cy, BinGames.Sim.TerrainGenV6.TerrainV6Const.ChunkSize))
                    {
                        continue;
                    }
                    target++;
                    if (_genV6Presenter.HasActiveChunk(cx, cy))
                    {
                        ready++;
                    }
                }
            }
            return target > 0 && ready >= target;
        }

        /// <summary>FG0-ARCH-06：当前画出来的据点 / 巡逻标记数（自检：迷雾外不画、休眠的也按“此刻”位置画）。</summary>
        public static int VisibleOutpostMarkerCount { get; private set; }

        public static bool Visible => _root != null && _root.activeSelf;
        public static WorldTerrainOverlay Terrain => _terrain;
        public static bool GenV6Active => _genV6Presenter != null && _genV6Root != null && _genV6Root.activeInHierarchy;
        public static bool IsRealSphereActive => GenV6Active && _genV6SphereTerrain != null && _genV6SphereTerrain.IsReady && !_suspendedForStrategicMap;
        public static bool IsSphereOrbitActive => IsRealSphereActive && _sphereOrbitActive;
        public static GameLogic.Terrain.PlanetSphereQuadtreeTerrain GenV6SphereTerrain => _genV6SphereTerrain;
        public static GameLogic.Terrain.PlanetRealSphereAtmoCloudRig GenV6AtmoCloudRig => _genV6AtmoCloudRig;
        public static float ActiveSphereRadiusM => _genV6SphereRadiusM;
        public static GameLogic.Terrain.TerrainV6WorldPresenter GenV6Presenter => _genV6Presenter;
        public static bool HasBoundEarthArtPack => _earthArtPack != null;
        public static bool HasAmbientDust => _ambientDust != null && _ambientDust.GameObject != null;
        public static int LoadedMarkerPrefabCount => MarkerPrefabCache.Count;
        public static int OwnedYooMarkerPrefabCount => OwnedYooMarkerPrefabs.Count;
        public static bool PcgReady => (_pcgProfile != null && _terrain != null && _terrain.PcgEnabled) || GenV6Active;
        public static bool TerrainShown => (_genV6Root != null && _genV6Root.activeInHierarchy) || (_terrainRoot != null && _terrainRoot.activeInHierarchy);
        public static int MarkerCount => Markers.Count;

        public static string MarkerKeyOf(string markerId)
        {
            if (string.IsNullOrEmpty(markerId)) return string.Empty;
            if (MarkerAttachedKey.TryGetValue(markerId, out string k)) return k;
            return MarkerPendingKey.TryGetValue(markerId, out string pk) ? pk : string.Empty;
        }

        /// <summary>
        /// 统一贴地高度采样（契约 B）：GenV6 激活时严格对齐渲染顶点真实世界坐标
        /// （TerrainV6MeshJobs 在 (cx*32 + vx*step) 采样并由 ChunkRoot 平移 +OriginOffset，
        /// 故世界 (wx, wz) 处的真实渲染高度为 SampleContinuousHeight(wx - off.x, wz - off.z) + off.y，消除 0.5m 对角错位）。
        /// </summary>
        public static float SampleGroundY(float wx, float wz)
        {
            if (GenV6Active && _genV6Presenter != null && _genV6Presenter.Renderer != null)
            {
                Vector3 off = _genV6Presenter.Renderer.OriginOffset;
                return _genV6Presenter.SampleContinuousHeight(wx - off.x, wz - off.z) + off.y;
            }
            return 0f;
        }

        /// <summary>契约 B：同时采样连续渲染高度与坡面法线（包含 OriginOffset 补偿）。</summary>
        public static bool TrySampleGround(float worldX, float worldZ, out float groundY, out Vector3 normal)
        {
            if (GenV6Active && _genV6Presenter != null && _genV6Presenter.Renderer != null)
            {
                Vector3 off = _genV6Presenter.Renderer.OriginOffset;
                BinGames.Sim.TerrainGenV6.ContinuousTerrainSample s = _genV6Presenter.SampleContinuous(worldX - off.x, worldZ - off.z);
                groundY = s.Height + off.y;
                Vector3 n = new Vector3(s.Normal.x, s.Normal.y, s.Normal.z);
                normal = n.sqrMagnitude > 1e-6f ? n.normalized : Vector3.up;
                return true;
            }
            groundY = 0f;
            normal = Vector3.up;
            return false;
        }

        /// <summary>
        /// 真 3D 球面表面投影接口：将逻辑 2D (wx, wz) 与离地偏置 heightOffset 投射为视图空间位置（已含 ViewOrigin 偏移）及球面法线旋转。
        /// </summary>
        public static bool TryProjectToSphereSurface(float wx, float heightOffset, float wz, out Vector3 viewPos, out Quaternion surfaceUpRot)
        {
            if (!IsRealSphereActive)
            {
                viewPos = default;
                surfaceUpRot = Quaternion.identity;
                return false;
            }
            float groundH = _genV6Presenter.SampleContinuousHeight(wx, wz);
            Unity.Mathematics.float3 localPos = BinGames.Sim.TerrainGenV6.PlanetSphereMath.FlatToSpherePos(
                wx, groundH + heightOffset, wz, _genV6CoreX, _genV6CoreY, _genV6SphereRadiusM, out Unity.Mathematics.float3 uDir);
            Unity.Mathematics.quaternion qUp = BinGames.Sim.TerrainGenV6.PlanetSphereMath.SphereUpRotation(uDir);
            Vector3 viewOrigin = _root != null ? _root.transform.position : BinGames.Sim.ViewOrigin.ToView(Vector3.zero);
            viewPos = new Vector3(localPos.x, localPos.y, localPos.z) + viewOrigin;
            surfaceUpRot = new Quaternion(qUp.value.x, qUp.value.y, qUp.value.z, qUp.value.w);
            return true;
        }

        /// <summary>
        /// 供 CameraDirector.PlanetCameraRigProvider 调用的真 3D 球面相机姿态计算：
        /// 低中空采用球面切平面 RTS 相机（保持 2D WASD/边缘平移/Follow/FlyTo 完全一致），
        /// 高空 AGL >= 650m 自动无缝切换为绕真球球心 360° 自由公转轨道相机。
        /// </summary>
        public static bool TryEvaluateCameraRig(
            Camera cam,
            Unity.Mathematics.float2 strategyFocus,
            float halfView,
            float? pitchOverrideDeg,
            float initialYawDeg,
            float dt,
            out Vector3 viewPosition,
            out Quaternion rotation,
            out float fovDeg,
            out float nearClip,
            out float farClip)
        {
            viewPosition = default;
            rotation = Quaternion.identity;
            fovDeg = 40f;
            nearClip = 0.5f;
            farClip = 2000f;

            if (!IsRealSphereActive || cam == null)
            {
                _sphereOrbitActive = false;
                return false;
            }

            // 超出单球周长范围（例如浮动原点 100,000 格远距自检）时回退平面切相机，确保 ViewOrigin 与 y=0 射线取格精度零回归
            float dxCore = strategyFocus.x - _genV6CoreX;
            float dzCore = strategyFocus.y - _genV6CoreY;
            float maxSphereDist = Mathf.PI * _genV6SphereRadiusM;
            if (dxCore * dxCore + dzCore * dzCore > maxSphereDist * maxSphereDist)
            {
                _sphereOrbitActive = false;
                return false;
            }

            CameraDirector.EvaluateTrueAltitudeRig(halfView, out float dist, out float pitchDeg, out fovDeg);
            if (pitchOverrideDeg.HasValue)
            {
                pitchDeg = pitchOverrideDeg.Value;
            }
            float agl = Mathf.Max(4f, dist * Mathf.Sin(pitchDeg * Mathf.Deg2Rad));
            Vector3 viewOrigin = _root != null ? _root.transform.position : BinGames.Sim.ViewOrigin.ToView(Vector3.zero);
            Vector3 sphereCenterLocal = new Vector3(_genV6CoreX, -_genV6SphereRadiusM, _genV6CoreY);
            Vector3 sphereCenterView = sphereCenterLocal + viewOrigin;

            float fy = _genV6Presenter.SampleContinuousHeight(strategyFocus.x, strategyFocus.y);
            Unity.Mathematics.float3 fpLocal = BinGames.Sim.TerrainGenV6.PlanetSphereMath.FlatToSpherePos(
                strategyFocus.x, fy, strategyFocus.y, _genV6CoreX, _genV6CoreY, _genV6SphereRadiusM, out Unity.Mathematics.float3 uDir);
            Unity.Mathematics.quaternion qUp = BinGames.Sim.TerrainGenV6.PlanetSphereMath.SphereUpRotation(uDir);
            Quaternion upRot = new Quaternion(qUp.value.x, qUp.value.y, qUp.value.z, qUp.value.w);
            Quaternion groundCamRot = upRot * Quaternion.Euler(pitchDeg, initialYawDeg, 0f);
            Vector3 groundCamFwd = groundCamRot * Vector3.forward;
            Vector3 groundCamLocal = new Vector3(fpLocal.x, fpLocal.y, fpLocal.z) - groundCamFwd * dist;
            Vector3 groundCamView = groundCamLocal + viewOrigin;

            if (!_sphereOrbitActive && agl >= OrbitEngageAglM)
            {
                Vector3 rel = groundCamLocal - sphereCenterLocal;
                _sphereOrbitDir = rel.sqrMagnitude > 1e-4f ? rel.normalized : Vector3.up;
                Vector3 r = groundCamRot * Vector3.right;
                r -= _sphereOrbitDir * Vector3.Dot(r, _sphereOrbitDir);
                if (r.sqrMagnitude < 1e-4f)
                {
                    r = Vector3.Cross(Mathf.Abs(_sphereOrbitDir.y) < 0.9f ? Vector3.up : Vector3.forward, _sphereOrbitDir);
                }
                _sphereOrbitRight = r.normalized;
                _sphereOrbitActive = true;
            }
            else if (_sphereOrbitActive && agl < OrbitExitAglM)
            {
                _sphereOrbitActive = false;
            }

            if (_sphereOrbitActive)
            {
                Vector3 orbitUp = Vector3.Cross(_sphereOrbitDir, _sphereOrbitRight);
                if (orbitUp.sqrMagnitude < 1e-4f)
                {
                    orbitUp = Vector3.forward;
                }
                else
                {
                    orbitUp.Normalize();
                }
                _sphereOrbitRight = Vector3.Cross(orbitUp, _sphereOrbitDir).normalized;

                Vector3 orbitCamView = sphereCenterView + _sphereOrbitDir * (_genV6SphereRadiusM + agl);
                Quaternion orbitCamRot = Quaternion.LookRotation(-_sphereOrbitDir, orbitUp);
                float blend = SmoothStep01(OrbitExitAglM, OrbitEngageAglM + 120f, agl);
                Vector3 groundRel = groundCamView - sphereCenterView;
                Vector3 orbitRel = orbitCamView - sphereCenterView;
                float groundDist = groundRel.magnitude;
                float orbitDist = orbitRel.magnitude;
                Vector3 groundDir = groundDist > 1e-4f ? (groundRel / groundDist) : Vector3.up;
                Vector3 orbitDir = orbitDist > 1e-4f ? (orbitRel / orbitDist) : Vector3.up;
                Vector3 blendedDir;
                if (Vector3.Dot(groundDir, orbitDir) < -0.999f)
                {
                    blendedDir = Quaternion.AngleAxis(blend * 180f, _sphereOrbitRight) * groundDir;
                }
                else
                {
                    Vector3 s = Vector3.Slerp(groundDir, orbitDir, blend);
                    blendedDir = s.sqrMagnitude > 1e-6f ? s.normalized : orbitDir;
                }
                float blendedDist = Mathf.Lerp(groundDist, orbitDist, blend);
                viewPosition = sphereCenterView + blendedDir * blendedDist;
                rotation = Quaternion.Slerp(groundCamRot, orbitCamRot, blend);
            }
            else
            {
                viewPosition = groundCamView;
                rotation = groundCamRot;
            }

            nearClip = Mathf.Lerp(0.35f, 8.0f, Mathf.Clamp01((agl - 30f) / 1500f));
            farClip = Mathf.Clamp(agl + _genV6SphereRadiusM * 2.6f + 1600f, 2000f, 12000f);
            return true;
        }

        /// <summary>契约 B：零 MeshCollider 连续地形射线求交（真球模式优先走 PlanetSphereQuadtreeTerrain.TryRaycastSurface）。</summary>
        public static bool TryRaycastGround(Ray ray, out Vector3 hitWorld, float maxDistance = 2000f)
        {
            if (IsRealSphereActive && _genV6SphereTerrain != null)
            {
                Ray viewRay = new Ray(BinGames.Sim.ViewOrigin.ToView(ray.origin), ray.direction);
                if (_genV6SphereTerrain.TryRaycastSurface(viewRay, out _, out Vector2 flatXZ, out float groundY))
                {
                    hitWorld = new Vector3(flatXZ.x, groundY, flatXZ.y);
                    return true;
                }
            }
            if (GenV6Active && _genV6Presenter != null && _genV6Presenter.TryRaycastContinuousWorld(ray, maxDistance, out hitWorld))
            {
                return true;
            }
            if (Mathf.Abs(ray.direction.y) > 1e-5f)
            {
                float t = -ray.origin.y / ray.direction.y;
                if (t >= 0f && t <= maxDistance)
                {
                    hitWorld = ray.origin + ray.direction * t;
                    hitWorld.y = 0f;
                    return true;
                }
            }
            hitWorld = Vector3.zero;
            return false;
        }

        /// <summary>契约 C：供 GM 工具覆盖 GenV6 视野区块半径（2~6，null 恢复默认 4 圈）。</summary>
        public static void SetViewRadiusChunksOverride(int? radiusChunks)
        {
            _gmViewRadiusOverride = radiusChunks.HasValue ? Mathf.Clamp(radiusChunks.Value, 2, 6) : (int?)null;
        }

        /// <summary>契约 C：供 GM 工具单独开关草海 / 动态水波交互 / 生态摆件与树木 / 风场飘叶与风沙 / 顶棚（5 参全 null 恢复默认；其余增量更新不互踩）。</summary>
        public static void SetFeatureVisibilityOverride(bool? grass, bool? waterInteract, bool? ecoProps, bool? windFx, bool? roofs)
        {
            if (!grass.HasValue && !waterInteract.HasValue && !ecoProps.HasValue && !windFx.HasValue && !roofs.HasValue)
            {
                _gmGrassOverride = null;
                _gmWaterInteractOverride = null;
                _gmEcoPropsOverride = null;
                _gmWindFxOverride = null;
                _gmRoofsOverride = null;
                if (_hasSavedWaterGlobalEnabledBeforeGm)
                {
                    BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.GlobalEnabled = _savedWaterGlobalEnabledBeforeGm;
                    _hasSavedWaterGlobalEnabledBeforeGm = false;
                }
                if (_hasSavedTrampleGlobalEnabledBeforeGm)
                {
                    BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.GlobalEnabled = _savedTrampleGlobalEnabledBeforeGm;
                    _hasSavedTrampleGlobalEnabledBeforeGm = false;
                }
                return;
            }

            if (grass.HasValue)
            {
                _gmGrassOverride = grass.Value;
                if (!_hasSavedTrampleGlobalEnabledBeforeGm)
                {
                    _savedTrampleGlobalEnabledBeforeGm = BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.GlobalEnabled;
                    _hasSavedTrampleGlobalEnabledBeforeGm = true;
                }
                BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.GlobalEnabled = grass.Value;
            }
            if (waterInteract.HasValue)
            {
                _gmWaterInteractOverride = waterInteract.Value;
                if (!_hasSavedWaterGlobalEnabledBeforeGm)
                {
                    _savedWaterGlobalEnabledBeforeGm = BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.GlobalEnabled;
                    _hasSavedWaterGlobalEnabledBeforeGm = true;
                }
                BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.GlobalEnabled = waterInteract.Value;
            }
            if (ecoProps.HasValue) _gmEcoPropsOverride = ecoProps.Value;
            if (windFx.HasValue) _gmWindFxOverride = windFx.Value;
            if (roofs.HasValue) _gmRoofsOverride = roofs.Value;
        }

        /// <summary>契约 C：供 GM 工具一键切换正式高清贴图 / 白盒对比模式。</summary>
        public static void SetVisualModeForGm(bool whitebox)
        {
            if (_gmWhiteboxMode == whitebox)
            {
                return;
            }
            _gmWhiteboxMode = whitebox;
            if (whitebox)
            {
                GameLogic.Terrain.TerrainV6CampaignBridge.BindPlanetArtPack("earth", null, BinGames.TerrainVisual.GenV6.TerrainVisualMode.Whitebox);
            }
            else if (_earthArtPack != null)
            {
                GameLogic.Terrain.TerrainV6CampaignBridge.BindPlanetArtPack("earth", _earthArtPack, BinGames.TerrainVisual.GenV6.TerrainVisualMode.Formal);
            }
        }

        /// <summary>离开星球表面切到室内或旧区域时立即恢复相机/URP/挂起位，防止状态泄漏。</summary>
        public static void OnExitPlanetView()
        {
            _orbitDragActive = false;
            _sphereOrbitActive = false;
            _genV6ZoomLod?.Restore();
            RestoreCampaignOrbitFarClip();
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.StrategicMap, false);
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.OrbitSpace, false);
            BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.StrategicMap, false);
            BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.OrbitSpace, false);
            if (_genV6VolumeGo != null && _genV6VolumeGo.activeSelf)
            {
                _genV6VolumeGo.SetActive(false);
            }
            _genV6SphereTerrain?.SetVisible(false);
            _genV6AtmoCloudRig?.SetVisible(false);
            SetVisible(false);
        }
        public static int VisibleMarkerCount
        {
            get
            {
                int n = 0;
                foreach (GameObject go in Markers.Values)
                {
                    if (go != null && go.activeSelf)
                    {
                        n++;
                    }
                }
                return n;
            }
        }

        public static bool TryGetMarkerPosition(string groupId, out Vector3 position)
        {
            if (Markers.TryGetValue(groupId, out GameObject go) && go != null)
            {
                if (MarkerLogicalPos.TryGetValue(groupId, out Vector2 lp))
                {
                    position = new Vector3(lp.x, SampleGroundY(lp.x, lp.y), lp.y);
                    return true;
                }
                position = BinGames.Sim.ViewOrigin.ToWorld(go.transform.position);
                return true;
            }
            position = default;
            return false;
        }

        public static void SetVisible(bool visible)
        {
            if (!visible && _root == null)
            {
                return;
            }
            EnsureRoot();
            if (_root.activeSelf != visible)
            {
                _root.SetActive(visible);
            }
            if (_genV6VolumeGo != null)
            {
                bool wantVol = visible && GameLogic.Settings.GameSettings.PostProcessEnabled && !_suspendedForStrategicMap;
                if (_genV6VolumeGo.activeSelf != wantVol)
                {
                    _genV6VolumeGo.SetActive(wantVol);
                }
            }
        }

        /// <summary>观察星球表面时每帧：流式加载跟随焦点、地貌窗口、队伍标记。</summary>
        public static void Tick(CampaignState state, GridCell focus)
        {
            if (state == null)
            {
                return;
            }
            EnsureRoot();
            _root.transform.position = BinGames.Sim.ViewOrigin.ToView(Vector3.zero);
            HomeGridService.Streamer(state).Tick(focus);

            if (GameLogic.UI.Kit.StrategicMapUIToolkit.IsOpen)
            {
                if (!_suspendedForStrategicMap)
                {
                    _suspendedForStrategicMap = true;
                    _genV6Presenter?.SetFarRingStrategicMapHidden(true);
                    _ambientDust?.SetVisible(false);
                }
                BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.StrategicMap, true);
                BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.StrategicMap, true);
                if (_genV6VolumeGo != null && _genV6VolumeGo.activeSelf)
                {
                    _genV6VolumeGo.SetActive(false);
                }
                if (_genV6OrbitRoot != null && _genV6OrbitRoot.activeSelf)
                {
                    _genV6OrbitRoot.SetActive(false);
                }
                _genV6SphereTerrain?.SetVisible(false);
                _genV6AtmoCloudRig?.SetVisible(false);
                if (_genV6Root != null && _genV6Root.activeSelf)
                {
                    _genV6Root.SetActive(false);
                }
                if (_terrainRoot != null && _terrainRoot.activeSelf)
                {
                    _terrainRoot.SetActive(false);
                }
                return;
            }
            if (_suspendedForStrategicMap)
            {
                _suspendedForStrategicMap = false;
                BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.StrategicMap, false);
                BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.StrategicMap, false);
                _genV6Presenter?.SetFarRingStrategicMapHidden(false);
                _ambientDust?.SetVisible(true);
                if (_genV6OrbitRoot != null && !_genV6OrbitRoot.activeSelf)
                {
                    _genV6OrbitRoot.SetActive(true);
                }
            }

            if (GameLogic.Terrain.TerrainV6CampaignBridge.EnableGenV6VisualInCampaign)
            {
                if (_terrainRoot != null && _terrainRoot.activeSelf)
                {
                    _terrainRoot.SetActive(false);
                }
                if (_genV6Root != null && !_genV6Root.activeSelf)
                {
                    _genV6Root.SetActive(true);
                }
                TickGenV6(state, focus);
            }
            else
            {
                if (_genV6Root != null && _genV6Root.activeSelf)
                {
                    _genV6Root.SetActive(false);
                }
                if (_terrain != null)
                {
                    // FG3-GEN-01（FG-GAP-021）：地貌是不透明的起伏网格，建造模式也保留（建造叠加层是它上面的半透明地格参考线），
                    // 不再让位——否则一开建造模式山脊就被压平。
                    if (!_terrainRoot.activeSelf)
                    {
                        _terrainRoot.SetActive(true);
                    }
                    if (HomeGridService.MapFor(state).TerrainSource is WorldGen.WorldTerrainSource src)
                    {
                        _terrain.SetReliefSeed(src.Params.SurfaceSeed);
                    }
                    _terrain.PollutionView = GameLogic.View.OverlayService.Active == GameLogic.View.OverlayKind.Pollution; // FG3-LOG-08：污染叠加层（普通视角同样按等级强调）。
                    _terrain.Update(state, focus);
                }
            }
            TickMarkers(state, focus);
            // FG0-ARCH-02：传送带（近景逐物品实例化 / 远景流动贴图），每帧一次 O(1) 调用，逐物品工作在 AOT。
            BeltNetworkService.Render(WorldView.Camera);
            PipeNetworkService.Render(WorldView.Camera);
        }

        private static void TickMarkers(CampaignState state, GridCell focus)
        {
            int chunk = Math.Max(1, GridContent.TuningInt("grid.chunk_size"));
            float radius = (Math.Max(0, GridContent.TuningInt("world.view_radius_chunks")) + 1) * chunk;
            LiveScratch.Clear();
            foreach (TransitGroupRecord g in WorldTransitSystem.Groups(state))
            {
                if (g == null)
                {
                    continue;
                }
                LiveScratch.Add(g.GroupId);
                bool near = Math.Abs(g.PosX - focus.X) <= radius && Math.Abs(g.PosY - focus.Y) <= radius;
                Markers.TryGetValue(g.GroupId, out GameObject go);
                if (!near)
                {
                    if (go != null && go.activeSelf)
                    {
                        go.SetActive(false);
                    }
                    continue;
                }
                if (go == null)
                {
                    go = CreateMarker(g.GroupId);
                    Markers[g.GroupId] = go;
                }
                if (!go.activeSelf)
                {
                    go.SetActive(true);
                }
                float gy = SampleGroundYCached(g.GroupId, (float)g.PosX, (float)g.PosY);
                MarkerLogicalPos[g.GroupId] = new Vector2((float)g.PosX, (float)g.PosY);
                if (IsRealSphereActive)
                {
                    PlaceMarkerOnPlanet(go.transform, (float)g.PosX, 0f, (float)g.PosY);
                }
                else
                {
                    go.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3((float)g.PosX, gy, (float)g.PosY));
                }
                // 菱形与立柱一起变色（到达态整个标记换色）；仅状态变化或首次创建时刷新材质，避免每帧 GetComponentsInChildren。
                if (!MarkerRaidState.TryGetValue(g.GroupId, out TransitGroupState lastState) || lastState != g.State
                    || !MarkerRenderers.TryGetValue(g.GroupId, out Renderer[] cachedRenderers) || cachedRenderers == null)
                {
                    Material want = g.State == TransitGroupState.Arrived ? _arrivedMaterial : _raidMaterial;
                    if (!MarkerRenderers.TryGetValue(g.GroupId, out cachedRenderers) || cachedRenderers == null)
                    {
                        go.GetComponentsInChildren(RendererScratch);
                        cachedRenderers = RendererScratch.ToArray();
                        RendererScratch.Clear();
                        MarkerRenderers[g.GroupId] = cachedRenderers;
                    }
                    for (int ri = 0; ri < cachedRenderers.Length; ri++)
                    {
                        Renderer r = cachedRenderers[ri];
                        if (r != null && r.sharedMaterial != want)
                        {
                            r.sharedMaterial = want;
                        }
                    }
                    MarkerRaidState[g.GroupId] = g.State;
                }
            }
            TickOutpostMarkers(state, focus, radius);
            TickRelicMarkers(state, focus, radius);
            TickAnchorMarkers(state, focus, radius);
            GoneScratch.Clear();
            foreach (KeyValuePair<string, GameObject> kv in Markers)
            {
                if (!LiveScratch.Contains(kv.Key))
                {
                    GoneScratch.Add(kv.Key);
                }
            }
            foreach (string id in GoneScratch)
            {
                ReleaseMarkerObject(id, Markers[id]);
                Markers.Remove(id);
                MarkerRaidState.Remove(id);
                MarkerRenderers.Remove(id);
                MarkerGroundCache.Remove(id);
                MarkerLogicalPos.Remove(id);
                MarkerPendingKey.Remove(id);
                MarkerAttachedKey.Remove(id);
                AnchorMarkerEntry.Remove(id);
                AnchorMarkerGenV6.Remove(id);
            }
        }

        /// <summary>
        /// FG0-ARCH-06：敌方据点与巡逻的标记——只画已探索区域里的（迷雾不泄露情报），只画镜头附近的；休眠的据点 / 巡逻用只读补算的“此刻”位置
        /// （<see cref="WorldOutpostSystem.PeekPatrolPosition"/>，不唤醒、不改状态：观察不改变结果）。美术是占位（B22）。
        /// </summary>
        private static void TickOutpostMarkers(CampaignState state, GridCell focus, float radius)
        {
            VisibleOutpostMarkerCount = 0;
            HomeGridMap map = HomeGridService.BoundMap(state);
            if (map == null)
            {
                return;
            }
            // FG8-GEN-02（DEBT-FG0ARCH06-06）：按空间桶只取镜头附近的据点（与据点总数无关）；巡逻只算据点在附近的那些（巡逻走不出折返半径）。
            NearScratch.Clear();
            float patrolReach = radius + 2f * Mathf.Max(24f, PatrolReachCells);
            WorldOutpostSystem.OutpostsNear(state, focus.X, focus.Y, patrolReach, NearScratch);
            foreach (OutpostRecord o in NearScratch)
            {
                if (Math.Abs(o.CellX - focus.X) <= radius && Math.Abs(o.CellY - focus.Y) <= radius)
                {
                    string outpostKey = ResolveOutpostPrefabKey(o);
                    PlaceOutpostMarker(o.OutpostId, o.CellX, o.CellY, focus, radius, map, isPatrol: false, formalKey: outpostKey);
                }
                // 巡逻按据点索引取（与巡逻总数无关，审查 P2）。
                PatrolScratch.Clear();
                WorldOutpostSystem.PatrolsOf(state, o.OutpostId, PatrolScratch);
                foreach (PatrolRecord p in PatrolScratch)
                {
                    if (p == null)
                    {
                        continue;
                    }
                    Vector2 at = WorldOutpostSystem.PeekPatrolPosition(state, p);
                    PlaceOutpostMarker(p.PatrolId, at.x, at.y, focus, radius, map, isPatrol: true, formalKey: null);
                }
            }
            PatrolScratch.Clear();
            NearScratch.Clear();
        }

        private static readonly List<OutpostRecord> NearScratch = new List<OutpostRecord>(32);
        private static readonly List<PatrolRecord> PatrolScratch = new List<PatrolRecord>(8);
        private static float PatrolReachCells => GridContent.TryGetTuning("outpost.patrol_radius_cells", out float r) ? Math.Max(r, 32f) : 32f;

        private static readonly List<WorldGen.WorldFeature> FeatureScratch = new List<WorldGen.WorldFeature>(16);

        /// <summary>FG3-GEN-01：已探索区域里、镜头附近的遗迹点（生成器点位，纯函数查询，不改状态）。占位外形：细高方尖碑（B22）。</summary>
        private static readonly List<string> RelicIds = new List<string>(8);
        private static GridCell _relicFocus = new GridCell(int.MinValue, int.MinValue);
        private static int _relicExploredRevision = -1;
        private static bool _relicGenV6Active;
        private static CampaignState _relicState;

        private static bool HasReadyPendingRelic()
        {
            for (int i = 0; i < RelicIds.Count; i++)
            {
                string id = RelicIds[i];
                if (MarkerPendingKey.TryGetValue(id, out string pk) && MarkerPrefabCache.ContainsKey(pk))
                {
                    return true;
                }
            }
            return false;
        }

        private static void TickRelicMarkers(CampaignState state, GridCell focus, float radius)
        {
            HomeGridMap map = HomeGridService.BoundMap(state);
            if (map == null)
            {
                VisibleRelicMarkerCount = 0;
                return;
            }
            bool genV6Now = GenV6Active;
            // 只在镜头移动超过 8 格、探索/状态/地形模式变化、或异步正式模型就绪时重查。
            if (ReferenceEquals(state, _relicState) && map.ExploredRevision == _relicExploredRevision
                && Env.HomeExplorationService.Revision == _relicStatusRevision
                && genV6Now == _relicGenV6Active
                && Math.Abs(focus.X - _relicFocus.X) < 8 && Math.Abs(focus.Y - _relicFocus.Y) < 8
                && !HasReadyPendingRelic())
            {
                foreach (string id in RelicIds)
                {
                    LiveScratch.Add(id);
                }
                return;
            }
            _relicState = state;
            _relicFocus = focus;
            _relicExploredRevision = map.ExploredRevision;
            _relicStatusRevision = Env.HomeExplorationService.Revision;
            _relicGenV6Active = genV6Now;
            RelicIds.Clear();
            VisibleRelicMarkerCount = 0;
            RecoveredRelicMarkerCount = 0;
            if (WorldGen.WorldGenService.ContextFor(state) == null)
            {
                return;
            }
            FeatureScratch.Clear();
            int r = (int)radius;
            WorldGen.WorldGenQuery.FeaturesIn(state, focus.X - r, focus.Y - r, focus.X + r, focus.Y + r, FeatureScratch);
            foreach (WorldGen.WorldFeature f in FeatureScratch)
            {
                // FG8-GEN-02：遗迹点 / 资源缓存 / 旧终端优先挂载正式 3D 模型（异步到位前用简洁占位），迷雾外不画、完工后缩放+灰化区分（B15）。
                if (f.Kind != WorldGen.WorldFeatureKind.Relic && f.Kind != WorldGen.WorldFeatureKind.Cache && f.Kind != WorldGen.WorldFeatureKind.Terminal)
                {
                    continue;
                }
                LiveScratch.Add(f.Id);
                RelicIds.Add(f.Id);
                Markers.TryGetValue(f.Id, out GameObject go);
                bool explored = map.IsExploredNoLoad(new GridCell(f.X, f.Y));
                if (!explored)
                {
                    if (go != null && go.activeSelf)
                    {
                        go.SetActive(false);
                    }
                    continue;
                }
                string wantKey = ResolveRelicPrefabKey(state, f);
                float baseScale = ResolveRelicScale(f.Kind);
                float gy = SampleGroundY(f.X, f.Y);
                if (go == null)
                {
                    go = new GameObject("RelicMarker_" + f.Id);
                    go.transform.SetParent(_root.transform, false);
                    Markers[f.Id] = go;
                }
                if (!go.activeSelf)
                {
                    go.SetActive(true);
                }
                MarkerLogicalPos[f.Id] = new Vector2(f.X, f.Y);
                if (IsRealSphereActive)
                {
                    PlaceMarkerOnPlanet(go.transform, f.X, 0f, f.Y);
                }
                else
                {
                    go.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(f.X, gy, f.Y));
                }

                // 保证主体视觉节点存在，且异步模型到达（或诱饵识破切换模型）时平滑原地替换。
                EnsureRelicBodyVisual(f, go.transform, wantKey, baseScale);

                // 破绽子组独立管理，防止主体换模误删；严格沿用 IsDecoy && !IsStaleRead 防穿帮。
                bool wantDecoyTell = Env.DecoyTerminalService.IsDecoy(state, f) && !Env.DecoyTerminalService.IsStaleRead(state, f.Id);
                Transform tellRoot = go.transform.Find("DecoyTellRoot");
                if (wantDecoyTell && tellRoot == null)
                {
                    var tr = new GameObject("DecoyTellRoot");
                    tr.transform.SetParent(go.transform, false);
                    AddDecoyTell(tr.transform, Env.DecoyTerminalService.VariantOf(state, f), f.X, f.Y, gy);
                }
                else if (!wantDecoyTell && tellRoot != null)
                {
                    UnityObjects.Release(tellRoot.gameObject);
                }

                // FG7-ENV-05：回收过的标记换成矮一截/灰化无发光态（形状 + 颜色双区分，B15）。
                bool done = Env.HomeExplorationService.IsRecovered(state, f.Id);
                ApplyRelicDoneAppearance(f, go.transform, baseScale, done);

                if (done)
                {
                    RecoveredRelicMarkerCount++;
                }
                VisibleRelicMarkerCount++;
            }
        }

        private static string ResolveRelicPrefabKey(CampaignState state, WorldGen.WorldFeature f)
        {
            if (f.Kind == WorldGen.WorldFeatureKind.Cache) return PrefabCache;
            if (f.Kind == WorldGen.WorldFeatureKind.Terminal)
            {
                // 诱饵终端未识破前必须用普通终端外观，绝不提前穿帮！
                if (Env.DecoyTerminalService.IsDecoy(state, f) && Env.DecoyTerminalService.IsIdentified(state, f.Id))
                {
                    return PrefabDecoyTerminal;
                }
                return PrefabTerminal;
            }
            return PrefabRelic;
        }

        private static float ResolveRelicScale(WorldGen.WorldFeatureKind kind)
        {
            if (kind == WorldGen.WorldFeatureKind.Cache) return 1.35f;
            if (kind == WorldGen.WorldFeatureKind.Terminal) return 1.45f;
            return 1.50f;
        }

        private static void EnsureRelicBodyVisual(WorldGen.WorldFeature f, Transform parent, string wantKey, float baseScale)
        {
            bool hasAttached = MarkerAttachedKey.TryGetValue(f.Id, out string attachedKey) && string.Equals(attachedKey, wantKey, StringComparison.Ordinal);
            Transform existingBody = parent.Find("Obelisk");
            if (hasAttached && existingBody != null)
            {
                return;
            }
            if (TryAcquireMarkerModel(wantKey, out GameObject model, castShadows: true))
            {
                if (existingBody != null)
                {
                    RecycleOrReleaseModel(existingBody.gameObject);
                }
                model.name = "Obelisk";
                model.transform.SetParent(parent, false);
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.Euler(0f, ((f.X * 37 + f.Y * 17) & 3) * 90f, 0f);
                model.transform.localScale = Vector3.one * baseScale;
                MarkerAttachedKey[f.Id] = wantKey;
                MarkerPendingKey.Remove(f.Id);
                return;
            }
            MarkerPendingKey[f.Id] = wantKey;
            if (existingBody == null)
            {
                GameObject body = GameObject.CreatePrimitive(PrimitiveType.Cube);
                UnityObjects.Release(body.GetComponent<Collider>());
                body.name = "Obelisk";
                body.transform.SetParent(parent, false);
                body.transform.localPosition = new Vector3(0f, 2f, 0f);
                body.transform.localRotation = Quaternion.Euler(0f, 45f, 0f);
                body.transform.localScale = new Vector3(0.9f, 4f, 0.9f);
                body.GetComponent<Renderer>().sharedMaterial = f.Kind == WorldGen.WorldFeatureKind.Cache ? _cacheMaterial
                    : f.Kind == WorldGen.WorldFeatureKind.Terminal ? _terminalMaterial : _relicMaterial;
            }
        }

        private static void ApplyRelicDoneAppearance(WorldGen.WorldFeature f, Transform parent, float baseScale, bool done)
        {
            Transform obelisk = parent.Find("Obelisk");
            if (obelisk == null) return;
            bool isFormal = MarkerAttachedKey.ContainsKey(f.Id);
            if (isFormal)
            {
                if (f.Kind == WorldGen.WorldFeatureKind.Relic)
                {
                    obelisk.localScale = Vector3.one * (done ? baseScale * 0.75f : baseScale);
                }
                else if (f.Kind == WorldGen.WorldFeatureKind.Cache)
                {
                    obelisk.localScale = new Vector3(baseScale, done ? baseScale * 0.55f : baseScale, baseScale);
                }
                else
                {
                    obelisk.localScale = new Vector3(baseScale, done ? baseScale * 0.72f : baseScale, baseScale);
                }
                obelisk.localPosition = Vector3.zero;
                ApplyDonePropertyBlock(obelisk.gameObject, done);
                return;
            }

            Vector3 full = f.Kind == WorldGen.WorldFeatureKind.Cache ? new Vector3(2.2f, 1.2f, 1.6f)
                : f.Kind == WorldGen.WorldFeatureKind.Terminal ? new Vector3(0.6f, 3f, 0.6f) : new Vector3(0.9f, 4f, 0.9f);
            Vector3 low = new Vector3(full.x, Mathf.Min(full.y, 1.6f) * 0.5f, full.z);
            obelisk.localScale = done ? low : full;
            obelisk.localPosition = new Vector3(0f, (done ? low.y : full.y) * 0.5f, 0f);
            Renderer rr = obelisk.GetComponent<Renderer>();
            Material want = done ? _relicDoneMaterial : f.Kind == WorldGen.WorldFeatureKind.Cache ? _cacheMaterial
                : f.Kind == WorldGen.WorldFeatureKind.Terminal ? _terminalMaterial : _relicMaterial;
            if (rr != null && want != null && rr.sharedMaterial != want)
            {
                rr.sharedMaterial = want;
            }
        }

        /// <summary>FG12-EVT-05：诱饵终端破绽——焦痕改为贴地羽化 Quad 贴花（去黑圆柱饼）；雷区为三枚贴地半埋金属盘。</summary>
        private static void AddDecoyTell(Transform parent, int variant, float wx, float wz, float baseGroundY)
        {
            if (variant == Env.DecoyTerminalService.VariantMines)
            {
                for (int i = 0; i < 3; i++)
                {
                    float a = i * 2.1f;
                    float dx = Mathf.Cos(a) * 1.6f;
                    float dz = Mathf.Sin(a) * 1.6f;
                    float ly = SampleGroundY(wx + dx, wz + dz) - baseGroundY + 0.04f;
                    GameObject mine = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    UnityObjects.Release(mine.GetComponent<Collider>());
                    mine.name = "DecoyMine";
                    mine.transform.SetParent(parent, false);
                    mine.transform.localPosition = new Vector3(dx, ly, dz);
                    mine.transform.localScale = new Vector3(0.55f, 0.16f, 0.55f);
                    var mr = mine.GetComponent<Renderer>();
                    mr.sharedMaterial = _decoyTellMaterial;
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    mr.receiveShadows = true;
                }
                return;
            }

            GameObject scorch = GameObject.CreatePrimitive(PrimitiveType.Quad);
            UnityObjects.Release(scorch.GetComponent<Collider>());
            scorch.name = "DecoyScorch";
            scorch.transform.SetParent(parent, false);
            scorch.transform.localPosition = new Vector3(0f, 0.03f, 0f);
            scorch.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            scorch.transform.localScale = new Vector3(3.4f, 3.4f, 1f);
            var sr = scorch.GetComponent<Renderer>();
            sr.sharedMaterial = _decoyScorchMaterial != null ? _decoyScorchMaterial : _decoyTellMaterial;
            sr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            sr.receiveShadows = false;
        }

        /// <summary>FG8-GEN-02：当前画出来的锚点标记数（自检读：迷雾外不画、预留区永不画）。</summary>
        public static int VisibleAnchorMarkerCount { get; private set; }

        /// <summary>
        /// FG8-GEN-02（FGR-GEN-024 / 042）：手工锚点在星球上的占位外形（B22）：模板的每个点位一个矮方块（Demo 地点的关键部分：入口光环、终端、节点、大门、主核心……），
        /// 室内入口是一座深色门框 + 入口保护范围的淡色地圈（说明“这一圈不能建造”）。只画镜头附近、已探索的；预留区永远不画（FGR-GEN-041）。纯表现，不改状态。
        /// </summary>
        private static void InjectLandmarkTemplatesIntoSource(GameLogic.Terrain.TerrainV6GridSource source, BinGames.TerrainVisual.GenV6.PlanetArtPack pack)
        {
            if (source == null || pack == null) return;
            if (ReferenceEquals(source, _lastInjectedTemplateSource) && ReferenceEquals(pack, _lastInjectedTemplatePack))
            {
                return;
            }
            _lastInjectedTemplateSource = source;
            _lastInjectedTemplatePack = pack;
            LandmarkTemplateScratch.Clear();
            var entries = pack.Landmarks?.Entries;
            if (entries != null)
            {
                for (int v = 0; v < entries.Length; v++)
                {
                    Vector3[] circles = entries[v].LocalColliderCircles;
                    if (circles == null) continue;
                    for (int c = 0; c < circles.Length; c++)
                    {
                        Vector3 lc = circles[c];
                        if (lc.z <= 0.01f) continue;
                        LandmarkTemplateScratch.Add(new BinGames.Sim.TerrainGenV6.TerrainV6LandmarkCircleTemplate
                        {
                            VariantIndex = v,
                            LocalX = lc.x,
                            LocalZ = lc.y,
                            Radius = lc.z,
                        });
                    }
                }
            }
            source.SetLandmarkCircleTemplates(LandmarkTemplateScratch);
        }

        private static void TickAnchorMarkers(CampaignState state, GridCell focus, float radius)
        {
            VisibleAnchorMarkerCount = 0;
            HomeGridMap map = HomeGridService.BoundMap(state);
            WorldGen.WorldPlan plan = WorldGen.WorldGenService.PlanFor(state);
            if (map == null || plan == null)
            {
                return;
            }
            foreach (WorldGen.PlannedAnchor a in plan.Anchors)
            {
                if (a.IsReserve)
                {
                    continue;
                }
                Vector2 entry = WorldGen.TerritoryAnchorChecks.EntryOf(state, a);
                float reach = radius + a.FootprintRadius;
                if (Math.Abs(a.OriginX - focus.X) > reach || Math.Abs(a.OriginY - focus.Y) > reach
                    || !map.IsExploredNoLoad(new GridCell(Mathf.RoundToInt(entry.x), Mathf.RoundToInt(entry.y))))
                {
                    continue;
                }
                if (!AnchorMarkerIds.TryGetValue(a.Id, out string id))
                {
                    id = "anchor:" + a.Id;
                    AnchorMarkerIds[a.Id] = id;
                }
                LiveScratch.Add(id);
                bool genV6Now = GenV6Active;
                // 入口挪过位、GenV6 贴地高度刚激活、或异步正式模型就绪时重建锚点。
                bool pendingReady = MarkerPendingKey.TryGetValue(id, out string pk) && MarkerPrefabCache.ContainsKey(pk);
                bool stale = Markers.TryGetValue(id, out GameObject go) && go != null
                             && ((!AnchorMarkerEntry.TryGetValue(id, out Vector2 builtAt) || (builtAt - entry).sqrMagnitude > 0.01f)
                                 || (!AnchorMarkerGenV6.TryGetValue(id, out bool builtV6) || builtV6 != genV6Now)
                                 || pendingReady);
                if (stale)
                {
                    ReleaseMarkerObject(id, go);
                    MarkerPendingKey.Remove(id);
                    MarkerAttachedKey.Remove(id);
                    go = null;
                }
                if (go == null)
                {
                    go = BuildAnchorMarker(id, a, entry);
                    Markers[id] = go;
                    AnchorMarkerEntry[id] = entry;
                    AnchorMarkerGenV6[id] = genV6Now;
                }
                if (!go.activeSelf)
                {
                    go.SetActive(true);
                }
                VisibleAnchorMarkerCount++;
            }
        }

        /// <summary>每个锚点标记建好时用的入口位置与贴地模式（变化后据此重建）。</summary>
        private static readonly Dictionary<string, Vector2> AnchorMarkerEntry = new Dictionary<string, Vector2>(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> AnchorMarkerGenV6 = new Dictionary<string, bool>(StringComparer.Ordinal);

        private static string ResolveAnchorPointKey(string pointKind)
        {
            if (pointKind == "gate") return PrefabAnchorGate;
            if (pointKind == "core") return PrefabAnchorCore;
            if (pointKind == "node" || pointKind == "terminal") return PrefabTerminal;
            if (pointKind == "entry") return PrefabAnchorEntryPad;
            return PrefabAnchorFallback;
        }

        private static float NormalizeAnchorScale(string key, float targetDiameter)
        {
            float baseWidth = 4.0f;
            if (key == PrefabTerminal) baseWidth = 1.11f;
            else if (key == PrefabAnchorEntryPad) baseWidth = 1.60f;
            else if (key == PrefabAntiAirSite) baseWidth = 1.60f;
            return Mathf.Clamp(targetDiameter / baseWidth, 0.55f, 2.5f);
        }

        private static string ResolveIndoorEntranceKey(WorldGen.PlannedAnchor a)
        {
            string s = (a.SurfaceId ?? a.Id ?? string.Empty).ToLowerInvariant();
            if (s.Contains("data_center") || s.Contains("datacenter"))
            {
                return PrefabDataCenterEntrance;
            }
            return PrefabRelayEntrance;
        }

        private static GameObject BuildAnchorMarker(string markerId, WorldGen.PlannedAnchor a, Vector2 entry)
        {
            var go = new GameObject("AnchorMarker_" + a.Id);
            go.transform.SetParent(_root.transform, false);
            go.transform.position = BinGames.Sim.ViewOrigin.ToView(Vector3.zero);
            string firstPending = null;
            bool anyAttached = false;

            foreach (WorldGen.PlannedAnchorPoint p in a.Points)
            {
                Vector2 at = p.Kind == "entry" ? entry : new Vector2(p.X, p.Y);
                float gy = SampleGroundY(at.x, at.y);
                float targetSpan = Mathf.Max(2.4f, p.Radius * 1.6f);
                string key = ResolveAnchorPointKey(p.Kind);
                if (a.IsIndoorEntrance && p.Kind == "entry")
                {
                    // 室内入口主体由下方正式入口门框承载，此处不重复摆平台。
                    continue;
                }
                if (TryAcquireMarkerModel(key, out GameObject model, castShadows: true))
                {
                    model.name = "Point_" + p.PointId;
                    model.transform.SetParent(go.transform, false);
                    PlaceMarkerOnPlanet(model.transform, at.x, 0f, at.y, -a.ForwardDeg + 90f, applyYaw: true);
                    model.transform.localScale = Vector3.one * NormalizeAnchorScale(key, targetSpan);
                    anyAttached = true;
                }
                else
                {
                    if (firstPending == null && !MarkerPrefabFailed.Contains(key))
                    {
                        firstPending = key;
                    }
                    GameObject part = GameObject.CreatePrimitive(p.Kind == "entry" ? PrimitiveType.Cylinder : PrimitiveType.Cube);
                    UnityObjects.Release(part.GetComponent<Collider>());
                    part.name = "Point_" + p.PointId;
                    part.transform.SetParent(go.transform, false);
                    float size = Mathf.Max(1f, p.Radius * 1.4f);
                    float h = p.Kind == "gate" ? 4f : p.Kind == "core" ? 3f : p.Kind == "entry" ? 0.05f : 1.4f;
                    PlaceMarkerOnPlanet(part.transform, at.x, h * 0.5f, at.y);
                    part.transform.localScale = p.Kind == "entry" ? new Vector3(size * 2f, 0.05f, size * 2f) : new Vector3(size, h, size);
                    part.GetComponent<Renderer>().sharedMaterial = _anchorMaterial;
                }
            }

            // FG9-FAC-02：铸造前哨核心区对空阵地（每炮位 1 座 env_prop_antiair_site_base，替代双圆柱）
            if (a.Id == Regions.FoundryOutpostLayout.RegionId)
            {
                foreach (Regions.FoundryOutpostLayout.Anchor g in Regions.FoundryOutpostLayout.BatteryPoints())
                {
                    WorldGen.TerritoryPlanner.ToWorld(a, g.Position.x, g.Position.y, out int gx, out int gyCell);
                    float gy = SampleGroundY(gx, gyCell);
                    if (TryAcquireMarkerModel(PrefabAntiAirSite, out GameObject aa, castShadows: true))
                    {
                        aa.name = "AaSite_" + g.Id;
                        aa.transform.SetParent(go.transform, false);
                        PlaceMarkerOnPlanet(aa.transform, gx, 0f, gyCell, -a.ForwardDeg + 90f, applyYaw: true);
                        aa.transform.localScale = Vector3.one * 1.5f;
                        anyAttached = true;
                    }
                    else
                    {
                        if (firstPending == null && !MarkerPrefabFailed.Contains(PrefabAntiAirSite))
                        {
                            firstPending = PrefabAntiAirSite;
                        }
                        GameObject barrel = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                        UnityObjects.Release(barrel.GetComponent<Collider>());
                        barrel.name = "AaBarrel_" + g.Id;
                        barrel.transform.SetParent(go.transform, false);
                        PlaceMarkerOnPlanet(barrel.transform, gx, 2f, gyCell);
                        barrel.transform.localScale = new Vector3(0.5f, 2f, 0.5f);
                        barrel.GetComponent<Renderer>().sharedMaterial = _anchorMaterial;
                    }
                }
            }

            if (a.IsIndoorEntrance)
            {
                float entryGy = SampleGroundY(entry.x, entry.y);
                string entranceKey = ResolveIndoorEntranceKey(a);
                if (TryAcquireMarkerModel(entranceKey, out GameObject gate, castShadows: true))
                {
                    gate.name = "GatePost";
                    gate.transform.SetParent(go.transform, false);
                    PlaceMarkerOnPlanet(gate.transform, entry.x, 0f, entry.y, -a.ForwardDeg + 90f, applyYaw: true);
                    gate.transform.localScale = Vector3.one * 1.35f;
                    anyAttached = true;
                }
                else
                {
                    if (firstPending == null && !MarkerPrefabFailed.Contains(entranceKey))
                    {
                        firstPending = entranceKey;
                    }
                    float rad = a.ForwardDeg * Mathf.Deg2Rad;
                    var side = new Vector2(Mathf.Sin(rad), -Mathf.Cos(rad));
                    for (int k = -1; k <= 1; k += 2)
                    {
                        GameObject post = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        UnityObjects.Release(post.GetComponent<Collider>());
                        post.name = "GatePost";
                        post.transform.SetParent(go.transform, false);
                        Vector2 pp = entry + side * (2.2f * k);
                        PlaceMarkerOnPlanet(post.transform, pp.x, 2f, pp.y);
                        post.transform.localScale = new Vector3(0.8f, 4f, 0.8f);
                        post.GetComponent<Renderer>().sharedMaterial = _gateMaterial;
                    }
                }
                if (a.ProtectRadius > 0)
                {
                    GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Quad);
                    UnityObjects.Release(ring.GetComponent<Collider>());
                    ring.name = "ProtectRing";
                    ring.transform.SetParent(go.transform, false);
                    PlaceDecalOnPlanet(ring.transform, entry.x, 0.04f, entry.y);
                    ring.transform.localScale = new Vector3(a.ProtectRadius * 2f, a.ProtectRadius * 2f, 1f);
                    var rr = ring.GetComponent<Renderer>();
                    rr.sharedMaterial = _protectRingMaterial != null ? _protectRingMaterial : _protectMaterial;
                    rr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    rr.receiveShadows = false;
                }
            }

            if (firstPending != null)
            {
                MarkerPendingKey[markerId] = firstPending;
            }
            else if (anyAttached)
            {
                MarkerAttachedKey[markerId] = a.IsIndoorEntrance ? ResolveIndoorEntranceKey(a) : PrefabAnchorCore;
                MarkerPendingKey.Remove(markerId);
            }
            return go;
        }

        /// <summary>FG7-ENV-05：当前画出来的“已回收”遗迹点标记数（自检读）。</summary>
        public static int RecoveredRelicMarkerCount { get; private set; }

        private static int _relicStatusRevision = -1;

        /// <summary>FG3-GEN-01：当前画出来的遗迹点标记数（自检：迷雾外不画）。</summary>
        public static int VisibleRelicMarkerCount { get; private set; }

        private static string FactionVariantSuffix(string territoryId)
        {
            if (string.IsNullOrEmpty(territoryId)) return "base";
            string lower = territoryId.ToLowerInvariant();
            if (lower.Contains("foundry")) return "foundry";
            if (lower.Contains("silent")) return "silent";
            if (lower.Contains("clarity") || lower.Contains("chemical") || lower.Contains("pristine")) return "pristine";
            if (lower.Contains("overclock")) return "overclocked";
            if (lower.Contains("fleet") || lower.Contains("whitetide") || lower.Contains("baptism")) return "whitetide";
            return "base";
        }

        private static string ResolveOutpostPrefabKey(OutpostRecord o)
        {
            bool isNest = o != null && string.Equals(o.Kind, WorldOutpostSystem.KindScoutNest, StringComparison.Ordinal);
            string suffix = FactionVariantSuffix(o?.TerritoryId);
            return (isNest ? "env_prop_scout_nest_" : "env_prop_outpost_") + suffix;
        }

        private static void PlaceOutpostMarker(string id, float x, float y, GridCell focus, float radius, HomeGridMap map, bool isPatrol, string formalKey)
        {
            LiveScratch.Add(id);
            Markers.TryGetValue(id, out GameObject go);
            bool near = Math.Abs(x - focus.X) <= radius && Math.Abs(y - focus.Y) <= radius;
            bool explored = near && map.IsExploredNoLoad(new GridCell(Mathf.RoundToInt(x), Mathf.RoundToInt(y)));
            if (!explored)
            {
                if (go != null && go.activeSelf)
                {
                    go.SetActive(false);
                }
                return;
            }
            if (go == null)
            {
                go = CreateOutpostMarker(id, isPatrol, formalKey);
                Markers[id] = go;
                if (!_placeholderLogged)
                {
                    _placeholderLogged = true;
                    TEngine.Log.Info("[WorldPlanetView] " + GameLogic.Localization.GameText.Get("outpost.placeholder"));
                }
            }
            else if (!isPatrol && !string.IsNullOrEmpty(formalKey))
            {
                // 若此前为占位或需要升级到正式据点模型，就地无损替换子视觉节点
                bool attached = MarkerAttachedKey.TryGetValue(id, out string curKey) && string.Equals(curKey, formalKey, StringComparison.Ordinal);
                if (!attached && TryAcquireMarkerModel(formalKey, out GameObject model, castShadows: true))
                {
                    Transform old = go.transform.Find("Tower");
                    if (old != null) RecycleOrReleaseModel(old.gameObject);
                    model.name = "Tower";
                    model.transform.SetParent(go.transform, false);
                    model.transform.localPosition = Vector3.zero;
                    model.transform.localRotation = Quaternion.identity;
                    model.transform.localScale = Vector3.one * 1.20f;
                    MarkerAttachedKey[id] = formalKey;
                    MarkerPendingKey.Remove(id);
                }
            }
            bool wasActive = go.activeSelf;
            if (!wasActive)
            {
                go.SetActive(true);
            }
            // FG8-EXP-03（DEBT-FG8GEN02-07）：巡逻标记平滑追上逻辑位置；真球模式下从独立逻辑 2D 字典读取，杜绝二次投影内吸。
            Vector2 prevLogical;
            if (!MarkerLogicalPos.TryGetValue(id, out prevLogical))
            {
                Vector3 shown = BinGames.Sim.ViewOrigin.ToWorld(go.transform.position);
                prevLogical = new Vector2(shown.x, shown.z);
            }
            Vector2 placed = isPatrol && wasActive ? SmoothPatrol(prevLogical, new Vector2(x, y), View.CameraDirector.RealDeltaTime()) : new Vector2(x, y);
            MarkerLogicalPos[id] = placed;
            float gy = SampleGroundYCached(id, placed.x, placed.y);
            if (IsRealSphereActive)
            {
                PlaceMarkerOnPlanet(go.transform, placed.x, 0f, placed.y);
            }
            else
            {
                go.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(placed.x, gy, placed.y));
            }
            VisibleOutpostMarkerCount++;
        }

        private static float SampleGroundYCached(string id, float wx, float wz)
        {
            bool genV6Now = GenV6Active;
            if (MarkerGroundCache.TryGetValue(id, out MarkerGroundCacheEntry c)
                && c.GenV6 == genV6Now
                && Mathf.Abs(c.X - wx) <= 1e-3f
                && Mathf.Abs(c.Y - wz) <= 1e-3f)
            {
                return c.GroundY;
            }
            float gy = SampleGroundY(wx, wz);
            MarkerGroundCache[id] = new MarkerGroundCacheEntry { X = wx, Y = wz, GroundY = gy, GenV6 = genV6Now };
            return gy;
        }

        /// <summary>FG8-EXP-03（DEBT-FG8GEN02-07）：巡逻标记这一帧画在哪——朝逻辑位置最多走 catchup × dt 格；相差超过 snap 格直接放过去。纯函数（自检直接断言）。</summary>
        public static Vector2 SmoothPatrol(Vector2 shown, Vector2 target, float dt)
        {
            float d = Vector2.Distance(shown, target);
            float snap = GridContent.TryGetTuning("outpost.patrol_view_snap", out float sv) && sv > 0f ? sv : 120f;
            float speed = GridContent.TryGetTuning("outpost.patrol_view_catchup", out float cv) && cv > 0f ? cv : 12f;
            float step = speed * Mathf.Max(0f, dt);
            if (d <= step || d > snap || d < 1e-4f)
            {
                return target;
            }
            return shown + (target - shown) / d * step;
        }

        private static GameObject CreateOutpostMarker(string id, bool isPatrol, string formalKey)
        {
            var go = new GameObject((isPatrol ? "PatrolMarker_" : "OutpostMarker_") + id);
            go.transform.SetParent(_root.transform, false);
            if (isPatrol)
            {
                // 巡逻保留轻量战术标记：低矮信标体 + 贴地柔和光环（避免塞入 30k 面敌机影响大地图性能）
                GameObject disc = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                UnityObjects.Release(disc.GetComponent<Collider>());
                disc.name = "Disc";
                disc.transform.SetParent(go.transform, false);
                disc.transform.localPosition = new Vector3(0f, 0.25f, 0f);
                disc.transform.localScale = new Vector3(1.6f, 0.35f, 1.6f);
                disc.GetComponent<Renderer>().sharedMaterial = _patrolMaterial;
                GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Quad);
                UnityObjects.Release(ring.GetComponent<Collider>());
                ring.name = "PatrolRing";
                ring.transform.SetParent(go.transform, false);
                ring.transform.localPosition = new Vector3(0f, 0.05f, 0f);
                ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                ring.transform.localScale = new Vector3(2.8f, 2.8f, 1f);
                var rr = ring.GetComponent<Renderer>();
                rr.sharedMaterial = _patrolRingMaterial != null ? _patrolRingMaterial : _patrolMaterial;
                rr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rr.receiveShadows = false;
                return go;
            }

            if (!string.IsNullOrEmpty(formalKey) && TryAcquireMarkerModel(formalKey, out GameObject model, castShadows: true))
            {
                model.name = "Tower";
                model.transform.SetParent(go.transform, false);
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
                model.transform.localScale = Vector3.one * 1.20f;
                MarkerAttachedKey[id] = formalKey;
                return go;
            }
            if (!string.IsNullOrEmpty(formalKey))
            {
                MarkerPendingKey[id] = formalKey;
            }
            GameObject body = GameObject.CreatePrimitive(PrimitiveType.Cube);
            UnityObjects.Release(body.GetComponent<Collider>());
            body.name = "Tower";
            body.transform.SetParent(go.transform, false);
            body.transform.localPosition = new Vector3(0f, 2.5f, 0f);
            body.transform.localScale = new Vector3(2.5f, 5f, 2.5f);
            body.GetComponent<Renderer>().sharedMaterial = _outpostMaterial;
            return go;
        }

        private static GameObject CreateMarker(string groupId)
        {
            var go = new GameObject("RaidMarker_" + groupId);
            go.transform.SetParent(_root.transform, false);
            GameObject diamond = GameObject.CreatePrimitive(PrimitiveType.Cube);
            UnityObjects.Release(diamond.GetComponent<Collider>()); // 不挡选中射线。
            diamond.name = "Diamond";
            diamond.transform.SetParent(go.transform, false);
            diamond.transform.localPosition = new Vector3(0f, 3.2f, 0f);
            diamond.transform.localRotation = Quaternion.Euler(45f, 0f, 45f);
            diamond.transform.localScale = new Vector3(1.6f, 1.6f, 1.6f);
            diamond.GetComponent<Renderer>().sharedMaterial = _raidMaterial;
            GameObject pillar = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            UnityObjects.Release(pillar.GetComponent<Collider>());
            pillar.name = "Pillar";
            pillar.transform.SetParent(go.transform, false);
            pillar.transform.localPosition = new Vector3(0f, 1.2f, 0f);
            pillar.transform.localScale = new Vector3(0.35f, 1.2f, 0.35f);
            pillar.GetComponent<Renderer>().sharedMaterial = _raidMaterial;
            return go;
        }

        private static void EnsureRoot()
        {
            if (_root != null)
            {
                return;
            }
            _root = new GameObject("[PlanetView]");
            _root.transform.position = BinGames.Sim.ViewOrigin.ToView(Vector3.zero); // FG15-SYS-02：根物体放在世界原点的画面位置（子物体用世界坐标作局部坐标）
            if (Application.isPlaying)
            {
                Object.DontDestroyOnLoad(_root);
            }
            _poolRoot = new GameObject("MarkerPool");
            _poolRoot.transform.SetParent(_root.transform, false);
            _poolRoot.SetActive(false);
            _terrainRoot = new GameObject("Terrain");
            _terrainRoot.transform.SetParent(_root.transform, false);
            _terrain = new WorldTerrainOverlay(_terrainRoot.transform, alpha: 0.4f, height: -0.05f, terrainView: true);
            _genV6Root = new GameObject("GenV6Terrain");
            _genV6Root.transform.SetParent(_root.transform, false);
            _ambientDust = new BinGames.TerrainVisual.GenV6.TerrainV6AmbientDust(_genV6Root.transform);
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.WaterLevelY = BinGames.Sim.TerrainGenV6.TerrainV6Const.DefaultWaterLevelY;
            HookEcologyProfileEvents();
            if (GameLogic.Terrain.TerrainV6CampaignBridge.EnableGenV6VisualInCampaign)
            {
                _terrainRoot.SetActive(false);
            }
            StartPlanetVisualAssetLoadsIfNeeded();
            Shader shader = BinGames.Presentation.PresentationMaterials.FindShader(BinGames.Presentation.PresentationMaterialUse.Lit); // PL-RP-02：随管线
            _raidMaterial = new Material(shader) { color = new Color(0.85f, 0.18f, 0.12f) };
            _arrivedMaterial = new Material(shader) { color = new Color(1f, 0.55f, 0.1f) };
            _outpostMaterial = new Material(shader) { color = new Color(0.45f, 0.12f, 0.35f) };
            _patrolMaterial = new Material(shader) { color = new Color(0.72f, 0.22f, 0.55f) };
            _relicMaterial = new Material(shader) { color = new Color(0.86f, 0.78f, 0.45f) };
            _relicDoneMaterial = new Material(shader) { color = new Color(0.42f, 0.44f, 0.46f) };
            _cacheMaterial = new Material(shader) { color = new Color(0.78f, 0.58f, 0.3f) };
            _terminalMaterial = new Material(shader) { color = new Color(0.5f, 0.8f, 0.85f) };
            _decoyTellMaterial = new Material(shader) { color = new Color(0.18f, 0.17f, 0.16f) };
            _anchorMaterial = new Material(shader) { color = new Color(0.55f, 0.55f, 0.58f) };
            _gateMaterial = new Material(shader) { color = new Color(0.16f, 0.14f, 0.22f) };
            _protectMaterial = new Material(shader) { color = new Color(0.95f, 0.85f, 0.4f, 0.35f) };
            _doneMpb = new MaterialPropertyBlock();
            InitOverlayDecalMaterials();
        }

        private static void InitOverlayDecalMaterials()
        {
            Shader unlitTrans = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Sprites/Default");
            if (unlitTrans == null) return;

            _decoyScorchTexture = BuildSoftScorchTexture(64);
            _decoyScorchMaterial = CreateTransparentUnlitMaterial("PlanetMarker_DecoyScorch", unlitTrans, _decoyScorchTexture, new Color(0.11f, 0.08f, 0.06f, 0.82f), 3001);

            _protectRingTexture = BuildSoftRingTexture(64, 0.84f, 0.96f, 0.06f);
            _protectRingMaterial = CreateTransparentUnlitMaterial("PlanetMarker_ProtectRing", unlitTrans, _protectRingTexture, new Color(0.96f, 0.82f, 0.34f, 0.62f), 3002);
            _patrolRingMaterial = CreateTransparentUnlitMaterial("PlanetMarker_PatrolRing", unlitTrans, _protectRingTexture, new Color(0.86f, 0.28f, 0.62f, 0.58f), 3003);
        }

        private static Material CreateTransparentUnlitMaterial(string name, Shader shader, Texture2D tex, Color tint, int queue)
        {
            var m = new Material(shader) { name = name, renderQueue = queue };
            if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", tex);
            if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", tex);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", tint);
            if (m.HasProperty("_Color")) m.SetColor("_Color", tint);
            if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
            if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);
            if (m.HasProperty("_ZWrite")) m.SetFloat("_ZWrite", 0f);
            if (m.HasProperty("_Cull")) m.SetFloat("_Cull", 0f);
            if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            return m;
        }

        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(1e-5f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        private static Texture2D BuildSoftScorchTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { name = "DecoyScorchTex", wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                float ny = (y + 0.5f) / size * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = (x + 0.5f) / size * 2f - 1f;
                    float angle = Mathf.Atan2(ny, nx);
                    float lobe = 1f + 0.14f * Mathf.Sin(angle * 5f + 0.7f) + 0.08f * Mathf.Cos(angle * 9f - 1.2f);
                    float r = Mathf.Sqrt(nx * nx + ny * ny) / lobe;
                    float a = Mathf.Clamp01(1f - SmoothStep01(0.22f, 0.96f, r));
                    a = a * a;
                    px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildSoftRingTexture(int size, float innerR, float outerR, float innerFillAlpha)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { name = "SoftRingTex", wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[size * size];
            float mid = (innerR + outerR) * 0.5f;
            float halfW = (outerR - innerR) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                float ny = (y + 0.5f) / size * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = (x + 0.5f) / size * 2f - 1f;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float ring = 1f - SmoothStep01(halfW * 0.3f, halfW, Mathf.Abs(r - mid));
                    float fill = r < innerR ? innerFillAlpha : 0f;
                    float edgeFade = r > outerR ? 0f : 1f;
                    float a = Mathf.Clamp01(Mathf.Max(ring, fill) * edgeFade);
                    px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            return tex;
        }

        private static bool TryAcquireMarkerModel(string key, out GameObject model, bool castShadows)
        {
            model = null;
            if (string.IsNullOrEmpty(key)) return false;

            if (MarkerModelPool.TryGetValue(key, out Stack<GameObject> pool))
            {
                while (pool.Count > 0)
                {
                    GameObject pooled = pool.Pop();
                    if (pooled != null)
                    {
                        ApplyDonePropertyBlock(pooled, done: false);
                        pooled.SetActive(true);
                        model = pooled;
                        return true;
                    }
                }
            }

            if (!MarkerPrefabCache.TryGetValue(key, out GameObject prefab) || prefab == null)
            {
                if (EditorPrefabResolver != null)
                {
                    GameObject resolved = EditorPrefabResolver(key);
                    if (resolved != null)
                    {
                        MarkerPrefabCache[key] = resolved;
                        prefab = resolved;
                    }
                }
                else if (Application.isPlaying)
                {
                    RequestMarkerPrefabLoad(key);
                }
            }
            if (prefab == null) return false;

            GameObject inst = Object.Instantiate(prefab);
            StripCollidersAndConfigureShadows(inst, castShadows);
            ModelPoolKey[inst] = key;
            model = inst;
            return true;
        }

        private static void StripCollidersAndConfigureShadows(GameObject go, bool castShadows)
        {
            if (go == null) return;
            ColliderScratch.Clear();
            go.GetComponentsInChildren(true, ColliderScratch);
            for (int i = 0; i < ColliderScratch.Count; i++)
            {
                if (ColliderScratch[i] != null) UnityObjects.Release(ColliderScratch[i]);
            }
            ColliderScratch.Clear();

            var mode = castShadows ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off;
            RendererScratch.Clear();
            go.GetComponentsInChildren(true, RendererScratch);
            for (int i = 0; i < RendererScratch.Count; i++)
            {
                Renderer rr = RendererScratch[i];
                if (rr != null)
                {
                    rr.shadowCastingMode = mode;
                    rr.receiveShadows = true;
                }
            }
            RendererScratch.Clear();
        }

        private static void ApplyDonePropertyBlock(GameObject go, bool done)
        {
            if (go == null) return;
            RendererScratch.Clear();
            go.GetComponentsInChildren(true, RendererScratch);
            for (int i = 0; i < RendererScratch.Count; i++)
            {
                Renderer rr = RendererScratch[i];
                if (rr == null) continue;
                if (!done)
                {
                    rr.SetPropertyBlock(null);
                }
                else
                {
                    _doneMpb ??= new MaterialPropertyBlock();
                    _doneMpb.Clear();
                    Color dim = new Color(0.42f, 0.44f, 0.46f, 1f);
                    _doneMpb.SetColor("_BaseColor", dim);
                    _doneMpb.SetColor("_Color", dim);
                    _doneMpb.SetColor("_EmissionColor", Color.black);
                    rr.SetPropertyBlock(_doneMpb);
                }
            }
            RendererScratch.Clear();
        }

        private static void RecycleOrReleaseModel(GameObject model)
        {
            if (model == null) return;
            if (_poolRoot != null && ModelPoolKey.TryGetValue(model, out string key))
            {
                if (!MarkerModelPool.TryGetValue(key, out Stack<GameObject> pool))
                {
                    pool = new Stack<GameObject>(4);
                    MarkerModelPool[key] = pool;
                }
                if (pool.Count < 16)
                {
                    ApplyDonePropertyBlock(model, done: false);
                    model.SetActive(false);
                    model.transform.SetParent(_poolRoot.transform, false);
                    pool.Push(model);
                    return;
                }
            }
            ModelPoolKey.Remove(model);
            UnityObjects.Release(model);
        }

        private static void ReleaseMarkerObject(string markerId, GameObject go)
        {
            if (go == null) return;
            ChildrenScratch.Clear();
            for (int i = 0; i < go.transform.childCount; i++)
            {
                ChildrenScratch.Add(go.transform.GetChild(i));
            }
            for (int i = 0; i < ChildrenScratch.Count; i++)
            {
                Transform ch = ChildrenScratch[i];
                if (ch != null && ModelPoolKey.ContainsKey(ch.gameObject))
                {
                    RecycleOrReleaseModel(ch.gameObject);
                }
            }
            ChildrenScratch.Clear();
            UnityObjects.Release(go);
        }

        private static void RequestMarkerPrefabLoad(string key)
        {
            if (string.IsNullOrEmpty(key) || MarkerPrefabCache.ContainsKey(key) || MarkerPrefabFailed.Contains(key) || !MarkerPrefabInFlight.Add(key))
            {
                return;
            }
            LoadMarkerPrefabAsync(_pcgLoadEpoch, key).Forget();
        }

        private static async UniTask LoadMarkerPrefabAsync(int epoch, string key)
        {
            GameObject loaded = null;
            try
            {
                loaded = await GameModule.Resource.LoadAssetAsync<GameObject>(key);
                if (epoch != _pcgLoadEpoch || _root == null) return;
                if (loaded == null)
                {
                    MarkerPrefabFailed.Add(key);
                    TEngine.Log.Warning($"[WorldPlanetView] 地标模型资源为空，回退占位 ({key})。");
                    return;
                }
                MarkerPrefabCache[key] = loaded;
                OwnedYooMarkerPrefabs.Add(key);
                loaded = null; // 所有权转交 Shutdown 成对卸载
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch)
                {
                    MarkerPrefabFailed.Add(key);
                    TEngine.Log.Warning($"[WorldPlanetView] 地标模型异步加载回退占位 ({key}): {e.Message}");
                }
            }
            finally
            {
                if (epoch == _pcgLoadEpoch)
                {
                    MarkerPrefabInFlight.Remove(key);
                }
                if (loaded != null)
                {
                    GameModule.Resource.UnloadAsset(loaded);
                }
            }
        }

        private static void StartPlanetVisualAssetLoadsIfNeeded()
        {
            if (!Application.isPlaying || _planetAssetsLoadDispatched)
            {
                return;
            }
            _planetAssetsLoadDispatched = true;
            int epoch = ++_pcgLoadEpoch;
            _taskPcgProfile = LoadPcgProfileAsync(epoch).Preserve();
            _taskArtPack = LoadPlanetArtPackAsync(epoch, "earth", "planet_earth_artpack").Preserve();
            _taskEcoAssets = LoadPlanetEcoAssetsAsync(epoch).Preserve();
            _taskRealisticVolume = LoadRealisticVolumeAsync(epoch).Preserve();
        }

        private static async UniTask LoadPcgProfileAsync(int epoch)
        {
            TerrainProfile profile = null;
            try
            {
                profile = await GameModule.Resource.LoadAssetAsync<TerrainProfile>("TerrainCampaignProfile");
                if (epoch != _pcgLoadEpoch || (_terrain == null && _genV6Root == null)) return;
                if (profile == null) throw new InvalidOperationException("PCG 地貌配置加载失败。");
                if (_terrain != null && !GameLogic.Terrain.TerrainV6CampaignBridge.EnableGenV6VisualInCampaign)
                {
                    _terrain.SetPcgProfile(profile);
                }
                _pcgProfile = profile;
                AttachPcgProfileToGenV6(profile);
                profile = null; // 所有权转交到 Shutdown，素材使用期间保持资源引用。
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch) TEngine.Log.Error("正式 PCG 地貌加载失败：" + e);
            }
            finally
            {
                // 离开战役后的晚到结果也必须释放，不能串到下一局。
                if (profile != null) GameModule.Resource.UnloadAsset(profile);
            }
        }

        private static async UniTask LoadPlanetArtPackAsync(int epoch, string planetId, string artPackAddress)
        {
            BinGames.TerrainVisual.GenV6.PlanetArtPack pack = null;
            try
            {
                pack = await GameModule.Resource.LoadAssetAsync<BinGames.TerrainVisual.GenV6.PlanetArtPack>(artPackAddress);
                if (epoch != _pcgLoadEpoch || _genV6Root == null) return;
                if (pack == null)
                {
                    TEngine.Log.Info($"[GenV6Terrain] 未找到正式星球美术包 {artPackAddress}，保持白盒降级模式。");
                    return;
                }
                _earthArtPack = pack;
                GameLogic.Terrain.TerrainV6CampaignBridge.BindPlanetArtPack(planetId, pack, BinGames.TerrainVisual.GenV6.TerrainVisualMode.Formal);
                pack = null; // 所有权转交到 Shutdown
                TEngine.Log.Info($"[GenV6Terrain] 已异步绑定正式星球美术包: {artPackAddress} (planet={planetId})");
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch) TEngine.Log.Warning($"[GenV6Terrain] 正式星球美术包加载回退白盒 ({artPackAddress}): {e.Message}");
            }
            finally
            {
                if (pack != null) GameModule.Resource.UnloadAsset(pack);
            }
        }

        private static async UniTask LoadPlanetEcoAssetsAsync(int epoch)
        {
            // 1. 生态 3D 套件包（树种、灌木、藤蔓、岩峰、故事摆件、水生植物）
            BinGames.TerrainVisual.GenV6.PlanetEcoPackV6 ecoPack = null;
            try
            {
                ecoPack = await GameModule.Resource.LoadAssetAsync<BinGames.TerrainVisual.GenV6.PlanetEcoPackV6>("planet_earth_eco_pack");
                if (epoch != _pcgLoadEpoch || _genV6Root == null) return;
                if (ecoPack != null)
                {
                    if (_earthEcoPack != null && _earthEcoPackOwnedByYoo)
                    {
                        GameModule.Resource.UnloadAsset(_earthEcoPack);
                    }
                    _earthEcoPack = ecoPack;
                    _earthEcoPackOwnedByYoo = true;
                    ecoPack = null;
                    _genV6GrassStreamer?.Dispose();
                    _genV6GrassStreamer = null;
                    _genV6EcoPropStreamer?.Dispose();
                    _genV6EcoPropStreamer = null;
                    _ecologyExtensionsConfigured = false;
                    TEngine.Log.Info("[GenV6Terrain] 已异步绑定地球生态资产包: planet_earth_eco_pack");
                }
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch) TEngine.Log.Info($"[GenV6Terrain] 生态资产包跳过（降级模式）: {e.Message}");
            }
            finally
            {
                if (ecoPack != null) GameModule.Resource.UnloadAsset(ecoPack);
            }

            // 2. 自然生态与构图规则配置（ECO-R01~R19 + 双风格预设）
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile ecoProfile = null;
            try
            {
                ecoProfile = await GameModule.Resource.LoadAssetAsync<BinGames.TerrainVisual.GenV6.TerrainEcologyProfile>("planet_earth_ecology_profile");
                if (epoch != _pcgLoadEpoch || _genV6Root == null) return;
                if (ecoProfile != null)
                {
                    _earthEcologyProfile = ecoProfile;
                    ecoProfile.ClampAll();
                    var b = GameLogic.Terrain.TerrainEcologyProfileBridge.ToBlittable(ecoProfile);
                    BinGames.Sim.TerrainEcologyKit.TerrainEcologySharedParams.Set(in b);
                    GameLogic.Terrain.TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in b);
                    ecoProfile = null;
                    TEngine.Log.Info("[GenV6Terrain] 已异步应用生态与构图配置: planet_earth_ecology_profile");
                }
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch) TEngine.Log.Info($"[GenV6Terrain] 生态配置跳过（使用默认参数）: {e.Message}");
            }
            finally
            {
                if (ecoProfile != null) GameModule.Resource.UnloadAsset(ecoProfile);
            }

            // 3. 水体视觉与动态交互配置
            BinGames.TerrainVisual.GenV6.TerrainWaterProfile waterProfile = null;
            try
            {
                waterProfile = await GameModule.Resource.LoadAssetAsync<BinGames.TerrainVisual.GenV6.TerrainWaterProfile>("planet_earth_water_profile");
                if (epoch != _pcgLoadEpoch || _genV6Root == null) return;
                if (waterProfile != null)
                {
                    _earthWaterProfile = waterProfile;
                    waterProfile.ApplyLiveShaderGlobals();
                    BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.WaterLevelY = BinGames.Sim.TerrainGenV6.TerrainV6Const.DefaultWaterLevelY;
                    BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.EnsureInstance();
                    waterProfile = null;
                    TEngine.Log.Info("[GenV6Terrain] 已异步应用水体配置与交互开关: planet_earth_water_profile");
                }
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch) TEngine.Log.Info($"[GenV6Terrain] 水体配置跳过（使用默认参数）: {e.Message}");
            }
            finally
            {
                if (waterProfile != null) GameModule.Resource.UnloadAsset(waterProfile);
            }
        }

        private static async UniTask LoadRealisticVolumeAsync(int epoch)
        {
            UnityEngine.Rendering.VolumeProfile loaded = null;
            try
            {
                loaded = await GameModule.Resource.LoadAssetAsync<UnityEngine.Rendering.VolumeProfile>("ter_earth_realistic_volume");
                if (epoch != _pcgLoadEpoch || _genV6Root == null) return;
                if (loaded == null)
                {
                    TEngine.Log.Info("[GenV6Terrain] 未找到 ter_earth_realistic_volume，沿用基础后处理 Volume。");
                    return;
                }
                _genV6VolumeAsset = loaded;
                _genV6VolumeOwnedByYoo = true;
                loaded = null;

                _genV6VolumeRuntime = Object.Instantiate(_genV6VolumeAsset);
                _genV6VolumeRuntime.name = "TerrainV6_CampaignRealisticVolume_Runtime";
                _genV6VolumeGo = new GameObject("TerrainV6_CampaignRealisticVolume")
                {
                    hideFlags = HideFlags.DontSave,
                };
                _genV6VolumeGo.transform.SetParent(_genV6Root.transform, false);
                _genV6Volume = _genV6VolumeGo.AddComponent<UnityEngine.Rendering.Volume>();
                _genV6Volume.isGlobal = true;
                _genV6Volume.priority = 10f; // 与 TerrainLab 一致，高于 PostProcessView 默认 0
                _genV6Volume.profile = _genV6VolumeRuntime;
                _genV6VolumeGo.SetActive(Visible && GameLogic.Settings.GameSettings.PostProcessEnabled && !_suspendedForStrategicMap);
                TEngine.Log.Info("[GenV6Terrain] 已加载正式写实后处理配置: ter_earth_realistic_volume (priority=10)");
            }
            catch (Exception e)
            {
                if (epoch == _pcgLoadEpoch) TEngine.Log.Info($"[GenV6Terrain] 写实后处理加载跳过: {e.Message}");
            }
            finally
            {
                if (loaded != null) GameModule.Resource.UnloadAsset(loaded);
            }
        }

        private static void HookEcologyProfileEvents()
        {
            if (_ecologyEventsHooked) return;
            _ecologyEventsHooked = true;
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile.OnLiveParamsChanged += HandleLiveEcoParamsChanged;
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile.OnTileParamsChanged += HandleTileEcoParamsChanged;
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile.OnRegenerateTerrainRequested += HandleRegenerateEcoTerrain;
        }

        private static void UnhookEcologyProfileEvents()
        {
            if (!_ecologyEventsHooked) return;
            _ecologyEventsHooked = false;
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile.OnLiveParamsChanged -= HandleLiveEcoParamsChanged;
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile.OnTileParamsChanged -= HandleTileEcoParamsChanged;
            BinGames.TerrainVisual.GenV6.TerrainEcologyProfile.OnRegenerateTerrainRequested -= HandleRegenerateEcoTerrain;
        }

        private static void HandleLiveEcoParamsChanged(BinGames.TerrainVisual.GenV6.TerrainEcologyProfile profile)
        {
            if (profile != null)
            {
                _earthEcologyProfile = profile;
                GameLogic.Terrain.TerrainEcologyProfileBridge.SyncToRuntime(profile);
            }
            SyncAmbientWindFromEcology();
        }

        private static void HandleTileEcoParamsChanged(BinGames.TerrainVisual.GenV6.TerrainEcologyProfile profile)
        {
            if (profile != null)
            {
                _earthEcologyProfile = profile;
                GameLogic.Terrain.TerrainEcologyProfileBridge.SyncToRuntime(profile);
            }
            _genV6GrassStreamer?.InvalidateAllTiles();
            _genV6EcoPropStreamer?.InvalidateAllTiles();
            SyncAmbientWindFromEcology();
        }

        private static void HandleRegenerateEcoTerrain(BinGames.TerrainVisual.GenV6.TerrainEcologyProfile profile)
        {
            if (profile != null)
            {
                _earthEcologyProfile = profile;
                GameLogic.Terrain.TerrainEcologyProfileBridge.SyncToRuntime(profile);
            }
            _genV6GrassStreamer?.InvalidateAllTiles();
            _genV6EcoPropStreamer?.InvalidateAllTiles();
            _genV6Presenter?.Dispose();
            _genV6Presenter = null;
        }

        private static void SyncAmbientWindFromEcology()
        {
            if (_genV6Presenter?.AmbientWindFx == null) return;
            var eco = _earthEcologyProfile != null
                ? GameLogic.Terrain.TerrainEcologyProfileBridge.ToBlittable(_earthEcologyProfile)
                : BinGames.Sim.TerrainEcologyKit.TerrainEcologySharedParams.Get();
            _genV6Presenter.AmbientWindFx.LeafCount = Mathf.RoundToInt(GameLogic.Terrain.TerrainV6AmbientWindFx.DefaultLeafCount * Mathf.Clamp01(eco.AmbientLeavesDensity));
            _genV6Presenter.AmbientWindFx.TumbleweedCount = Mathf.RoundToInt(GameLogic.Terrain.TerrainV6AmbientWindFx.DefaultTumbleweedCount * Mathf.Clamp01(eco.AmbientTumbleweedDensity));
            _genV6Presenter.AmbientWindFx.EnableLeaves = eco.AmbientLeavesDensity > 0.01f;
            _genV6Presenter.AmbientWindFx.EnableTumbleweeds = eco.AmbientTumbleweedDensity > 0.01f;
        }

        private static void AttachPcgProfileToGenV6(TerrainProfile profile)
        {
            if (profile == null || _genV6Presenter == null) return;
            Material gm = profile.GroundMaterial;
            Texture soilTex = gm != null && gm.HasProperty("_SoilTex") ? gm.GetTexture("_SoilTex") : null;
            Texture soilNormal = gm != null && gm.HasProperty("_SoilNormal") ? gm.GetTexture("_SoilNormal") : null;
            Texture cliffTex = gm != null && gm.HasProperty("_CliffTex") ? gm.GetTexture("_CliffTex") : null;
            _genV6Presenter.AttachCampaignDetailAssets(
                soilTex,
                soilNormal,
                cliffTex,
                profile.RockMesh,
                profile.RockVariantMesh,
                profile.PropMaterial);
        }

        /// <summary>离开世界：销毁全部表现对象与材质、成对释放美术包与缓存模型、清除注册表悬空引用。</summary>
        public static void Shutdown()
        {
            _pcgLoadEpoch++;
            _planetAssetsLoadDispatched = false;
            _taskPcgProfile = default;
            _taskArtPack = default;
            _taskEcoAssets = default;
            _taskRealisticVolume = default;
            UnhookEcologyProfileEvents();
            _ambientDust?.Dispose();
            _ambientDust = null;
            _genV6GrassStreamer?.Dispose();
            _genV6GrassStreamer = null;
            _genV6EcoPropStreamer?.Dispose();
            _genV6EcoPropStreamer = null;
            _ecologyExtensionsConfigured = false;
            if (_genV6VolumeRuntime != null)
            {
                UnityObjects.Release(_genV6VolumeRuntime);
                _genV6VolumeRuntime = null;
            }
            if (_genV6VolumeGo != null)
            {
                UnityObjects.Release(_genV6VolumeGo);
                _genV6VolumeGo = null;
            }
            _genV6Volume = null;
            if (_genV6VolumeAsset != null && _genV6VolumeOwnedByYoo)
            {
                GameModule.Resource.UnloadAsset(_genV6VolumeAsset);
            }
            _genV6VolumeAsset = null;
            _genV6VolumeOwnedByYoo = false;
            if (_earthEcoPack != null && _earthEcoPackOwnedByYoo)
            {
                GameModule.Resource.UnloadAsset(_earthEcoPack);
            }
            _earthEcoPack = null;
            _earthEcoPackOwnedByYoo = false;
            if (_earthEcologyProfile != null)
            {
                GameModule.Resource.UnloadAsset(_earthEcologyProfile);
                _earthEcologyProfile = null;
            }
            if (_earthWaterProfile != null)
            {
                GameModule.Resource.UnloadAsset(_earthWaterProfile);
                _earthWaterProfile = null;
            }
            if (_genV6SphereTerrain != null)
            {
                _genV6SphereTerrain.Dispose();
                _genV6SphereTerrain = null;
            }
            if (_genV6AtmoCloudRig != null)
            {
                _genV6AtmoCloudRig.Dispose();
                _genV6AtmoCloudRig = null;
            }
            _genV6SphereBuilt = false;
            _genV6SphereArtPackRef = null;
            _genV6SphereSeed = 0;
            _genV6SphereCoreX = 0;
            _genV6SphereCoreY = 0;
            _genV6SphereWhiteTide = false;
            _genV6SphereFormalArt = false;
            _genV6SphereBuiltRadiusM = 0f;
            if (_exploredMaskTex != null)
            {
                UnityObjects.Release(_exploredMaskTex);
                _exploredMaskTex = null;
            }
            _exploredMaskBytes = null;
            _exploredMaskRevision = -1;
            _exploredMaskCenterX = int.MinValue;
            _exploredMaskCenterZ = int.MinValue;
            _sphereOrbitActive = false;
            _sphereOrbitDir = Vector3.up;
            _sphereOrbitRight = Vector3.right;
            if (_genV6OrbitRoot != null)
            {
                UnityObjects.Release(_genV6OrbitRoot);
                _genV6OrbitRoot = null;
            }
            RestoreCampaignOrbitFarClip();
            _genV6ZoomLod?.Dispose();
            _genV6ZoomLod = null;
            _orbitDragActive = false;
            _mismatchLogged = false;
            _gmViewRadiusOverride = null;
            _gmGrassOverride = null;
            _gmWaterInteractOverride = null;
            _gmEcoPropsOverride = null;
            _gmWindFxOverride = null;
            _gmRoofsOverride = null;
            _gmWhiteboxMode = false;
            if (_hasSavedWaterGlobalEnabledBeforeGm)
            {
                BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.GlobalEnabled = _savedWaterGlobalEnabledBeforeGm;
                _hasSavedWaterGlobalEnabledBeforeGm = false;
            }
            if (_hasSavedTrampleGlobalEnabledBeforeGm)
            {
                BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.GlobalEnabled = _savedTrampleGlobalEnabledBeforeGm;
                _hasSavedTrampleGlobalEnabledBeforeGm = false;
            }
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.ClearAllExternalSuspends();
            BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.ClearAllExternalSuspends();
            Shader.SetGlobalVector(PropGrassInteractWS, Vector4.zero);
            Shader.SetGlobalFloat(PropGlobalSilenceDesaturation, 0f);
            BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.ResetSimulation();
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.ResetSimulation();
            _genV6Presenter?.Dispose();
            _genV6Presenter = null;
            _genV6Root = null;
            _genV6Seed = 0;
            _genV6CoreX = 0;
            _genV6CoreY = 0;
            _genV6SourceId = null;
            _lastInjectedTemplateSource = null;
            _lastInjectedTemplatePack = null;
            HomeValleyController.ClearExternalWorldMarkers();
            GameLogic.Terrain.TerrainV6ObstacleBridge.ResetActiveUnitSyncCache();
            _genV6Logged = false;
            _suspendedForStrategicMap = false;
            _terrain?.Dispose();
            _terrain = null;
            // 先清除注册表主题引用，再卸载美术包，避免重进同种子战役持有悬空对象。
            GameLogic.Terrain.TerrainV6CampaignBridge.ClearPlanetArtPack("earth");
            if (_earthArtPack != null)
            {
                GameModule.Resource.UnloadAsset(_earthArtPack);
                _earthArtPack = null;
            }
            SyncedObstacleRevBySite.Clear();
            StaleObstacleSitesScratch.Clear();
            if (_pcgProfile != null)
            {
                GameModule.Resource.UnloadAsset(_pcgProfile);
                _pcgProfile = null;
            }
            // 成对卸载所有通过 YooAsset 异步加载的地标 Prefab（不误卸 EditorPrefabResolver 返回的工程资产）。
            foreach (string key in OwnedYooMarkerPrefabs)
            {
                if (MarkerPrefabCache.TryGetValue(key, out GameObject pf) && pf != null)
                {
                    GameModule.Resource.UnloadAsset(pf);
                }
            }
            OwnedYooMarkerPrefabs.Clear();
            MarkerPrefabCache.Clear();
            MarkerPrefabInFlight.Clear();
            MarkerPrefabFailed.Clear();
            MarkerPendingKey.Clear();
            MarkerAttachedKey.Clear();
            MarkerModelPool.Clear();
            ModelPoolKey.Clear();
            AnchorMarkerEntry.Clear();
            AnchorMarkerGenV6.Clear();
            AnchorMarkerIds.Clear();
            MarkerRaidState.Clear();
            MarkerRenderers.Clear();
            MarkerGroundCache.Clear();
            MarkerLogicalPos.Clear();
            _terrainRoot = null;
            _poolRoot = null;
            Markers.Clear();
            if (_root != null)
            {
                UnityObjects.Release(_root);
                _root = null;
            }
            if (_raidMaterial != null)
            {
                UnityObjects.Release(_raidMaterial);
                _raidMaterial = null;
            }
            if (_arrivedMaterial != null)
            {
                UnityObjects.Release(_arrivedMaterial);
                _arrivedMaterial = null;
            }
            if (_outpostMaterial != null)
            {
                UnityObjects.Release(_outpostMaterial);
                _outpostMaterial = null;
            }
            if (_patrolMaterial != null)
            {
                UnityObjects.Release(_patrolMaterial);
                _patrolMaterial = null;
            }
            if (_relicMaterial != null)
            {
                UnityObjects.Release(_relicMaterial);
                _relicMaterial = null;
            }
            if (_relicDoneMaterial != null)
            {
                UnityObjects.Release(_relicDoneMaterial);
                _relicDoneMaterial = null;
            }
            // FG8-GEN-02：缓存 / 终端 / 锚点 / 室内入口 / 贴花材质成对释放。
            foreach (Material m in new[] { _cacheMaterial, _terminalMaterial, _decoyTellMaterial, _anchorMaterial, _gateMaterial, _protectMaterial, _decoyScorchMaterial, _protectRingMaterial, _patrolRingMaterial })
            {
                if (m != null)
                {
                    UnityObjects.Release(m);
                }
            }
            _cacheMaterial = _terminalMaterial = _decoyTellMaterial = _anchorMaterial = _gateMaterial = _protectMaterial = null;
            _decoyScorchMaterial = _protectRingMaterial = _patrolRingMaterial = null;
            if (_decoyScorchTexture != null)
            {
                UnityObjects.Release(_decoyScorchTexture);
                _decoyScorchTexture = null;
            }
            if (_protectRingTexture != null)
            {
                UnityObjects.Release(_protectRingTexture);
                _protectRingTexture = null;
            }
            _doneMpb?.Clear();
            VisibleAnchorMarkerCount = 0;
            VisibleRelicMarkerCount = 0;
            RecoveredRelicMarkerCount = 0;
            _relicStatusRevision = -1;
            _relicGenV6Active = false;
            RelicIds.Clear();
            _relicState = null;
            VisibleOutpostMarkerCount = 0;
        }

        private static void TickGenV6(CampaignState state, GridCell focus)
        {
            if (_genV6Root == null || state == null) return;
            HomeGridMap map = HomeGridService.MapFor(state);
            int seed = state.World != null ? state.World.WorldSeed : state.RandomSeed;
            GridCell core = HomeGridService.CorePivot(state);
            string sourceId = state.Grid?.TerrainSourceId ?? string.Empty;

            if (_genV6Presenter == null || _genV6Seed != seed || _genV6CoreX != core.X || _genV6CoreY != core.Y ||
                !string.Equals(_genV6SourceId, sourceId, StringComparison.Ordinal))
            {
                _genV6GrassStreamer?.Dispose();
                _genV6GrassStreamer = null;
                _genV6EcoPropStreamer?.Dispose();
                _genV6EcoPropStreamer = null;
                _ecologyExtensionsConfigured = false;
                _genV6Presenter?.Dispose();
                _sphereOrbitActive = false;
                _genV6SphereBuilt = false;
                _genV6SphereTerrain?.SetVisible(false);
                _genV6AtmoCloudRig?.SetVisible(false);
                _exploredMaskRevision = -1;
                RestoreCampaignOrbitFarClip();
                var ctx = GameLogic.Terrain.TerrainV6CampaignBridge.GetOrCreateCampaignContext(state);
                _genV6Presenter = new GameLogic.Terrain.TerrainV6WorldPresenter(ctx, _genV6Root.transform);
                _genV6Seed = seed;
                _genV6CoreX = core.X;
                _genV6CoreY = core.Y;
                _genV6SourceId = sourceId;
                _genV6Logged = false;
                SyncedObstacleRevBySite.Clear();
                MarkerGroundCache.Clear();
                MarkerLogicalPos.Clear();
                if (_pcgProfile != null)
                {
                    AttachPcgProfileToGenV6(_pcgProfile);
                }
            }
            // 环境风沙仅在 Shutdown 释放；若缺失则按需懒创建，绝不在首帧或重建 Presenter 时误删。
            _ambientDust ??= new BinGames.TerrainVisual.GenV6.TerrainV6AmbientDust(_genV6Root.transform);
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.WaterLevelY = BinGames.Sim.TerrainGenV6.TerrainV6Const.DefaultWaterLevelY;
            Shader.SetGlobalFloat(PropGlobalSilenceDesaturation, 0f);
            if (_genV6VolumeGo != null)
            {
                bool wantVol = Visible && GameLogic.Settings.GameSettings.PostProcessEnabled && !_suspendedForStrategicMap;
                if (_genV6VolumeGo.activeSelf != wantVol) _genV6VolumeGo.SetActive(wantVol);
            }

            int cfgRadius = Math.Max(1, GridContent.TuningInt("world.view_radius_chunks"));
            int radius = _gmViewRadiusOverride ?? Math.Max(DefaultGenV6VisualRadiusChunks, cfgRadius);
            double gameSec = state.Clock != null ? state.Clock.GameSeconds : GameClock.GameSeconds;
            float normalizedTime01 = (float)(GameClock.HourOfDay(gameSec) / 24.0);
            bool pollutionView = GameLogic.View.OverlayService.Active == GameLogic.View.OverlayKind.Pollution;
            bool whiteTideRevealed = Endgame.BeachheadService.Landed(state) || _genV6Presenter.Context.WhiteTideActivated;

            Camera activeCam = WorldView.Camera != null ? WorldView.Camera : Camera.main;
            Vector3 viewOrigin = _root != null ? _root.transform.position : Vector3.zero;
            Vector3 off = _genV6Presenter.Renderer != null ? _genV6Presenter.Renderer.OriginOffset : Vector3.zero;
            float focusGroundY = _genV6Presenter.SampleContinuousHeight(focus.X - off.x, focus.Y - off.z) + off.y;
            Vector3 focusWorld = new Vector3(focus.X, focusGroundY, focus.Y);

            _genV6ZoomLod ??= new GameLogic.Terrain.TerrainV6ZoomLodController();
            _genV6ZoomLod.IsTrueSphereMode = true;
            BinGames.TerrainVisual.GenV6.TerrainV6ZoomLodSnapshot zoomSnap = _genV6ZoomLod.UpdateForCamera(
                activeCam,
                focusWorld,
                focusGroundY,
                Time.unscaledDeltaTime,
                viewOrigin,
                isTeleport: !Application.isPlaying,
                applyCameraOverrides: false);

            // 读取真 3D 球面运行配置（默认半径 PlanetSphereMath.DefaultRadiusM = 1600m）
            BinGames.TerrainVisual.GenV6.TerrainSeamlessRuntimeConfig seamlessCfg = BinGames.TerrainVisual.GenV6.TerrainSeamlessRuntimeConfig.Current;
            float cfgRadiusM = (seamlessCfg.IsInitialized && !float.IsNaN(seamlessCfg.RealPlanetRadiusM) && seamlessCfg.RealPlanetRadiusM > 100f)
                ? Mathf.Clamp(seamlessCfg.RealPlanetRadiusM, 800f, 3000f)
                : BinGames.Sim.TerrainGenV6.PlanetSphereMath.DefaultRadiusM;
            float lodDetail = (seamlessCfg.IsInitialized && !float.IsNaN(seamlessCfg.RealPlanetLodDetail) && seamlessCfg.RealPlanetLodDetail > 0.01f)
                ? Mathf.Clamp(seamlessCfg.RealPlanetLodDetail, 0.6f, 1.6f)
                : 1.0f;
            float cloudAltM = (seamlessCfg.IsInitialized && !float.IsNaN(seamlessCfg.RealPlanetCloudAltitudeM) && seamlessCfg.RealPlanetCloudAltitudeM > 1f)
                ? Mathf.Clamp(seamlessCfg.RealPlanetCloudAltitudeM, 80f, 420f)
                : 190f;
            _genV6SphereRadiusM = cfgRadiusM;

            if (_root != null && _genV6OrbitRoot == null)
            {
                _genV6OrbitRoot = new GameObject("TerrainV6_CampaignOrbitRoot")
                {
                    hideFlags = HideFlags.DontSave,
                };
                _genV6OrbitRoot.transform.SetParent(_root.transform, false);
            }
            if (_genV6OrbitRoot != null && _genV6SphereTerrain == null)
            {
                _genV6SphereTerrain = new GameLogic.Terrain.PlanetSphereQuadtreeTerrain(_genV6OrbitRoot.transform);
                _genV6SphereBuilt = false;
            }
            if (_genV6OrbitRoot != null && _genV6AtmoCloudRig == null)
            {
                _genV6AtmoCloudRig = new GameLogic.Terrain.PlanetRealSphereAtmoCloudRig(_genV6OrbitRoot.transform);
            }

            bool useFormalArt = !_gmWhiteboxMode && _earthArtPack != null;
            if (_genV6SphereTerrain != null && _genV6Presenter?.Context?.Source?.Plan != null)
            {
                bool needRebuild = !_genV6SphereBuilt
                                   || _genV6SphereSeed != seed
                                   || _genV6SphereCoreX != core.X
                                   || _genV6SphereCoreY != core.Y
                                   || _genV6SphereWhiteTide != whiteTideRevealed
                                   || _genV6SphereFormalArt != useFormalArt
                                   || !ReferenceEquals(_genV6SphereArtPackRef, _earthArtPack)
                                   || Mathf.Abs(_genV6SphereBuiltRadiusM - _genV6SphereRadiusM) > 1f;
                if (needRebuild)
                {
                    _genV6SphereTerrain.Rebuild(_genV6Presenter.Context.Source.Plan, _genV6SphereRadiusM, whiteTideRevealed, _earthArtPack, useFormalArt);
                    _genV6SphereBuilt = true;
                    _genV6SphereSeed = seed;
                    _genV6SphereCoreX = core.X;
                    _genV6SphereCoreY = core.Y;
                    _genV6SphereWhiteTide = whiteTideRevealed;
                    _genV6SphereFormalArt = useFormalArt;
                    _genV6SphereArtPackRef = _earthArtPack;
                    _genV6SphereBuiltRadiusM = _genV6SphereRadiusM;
                    _exploredMaskRevision = -1;
                }
            }

            // 强制清除假曲率下弯与棋盘格 dither 过渡开关（真球零平面块、零方形边框、零 dither）
            Shader.SetGlobalVector(PropTerrainCurvatureParams, new Vector4(0f, 0f, 0f, _genV6SphereRadiusM));
            Vector4 ecoB = Shader.GetGlobalVector(PropEcoTransitionFadeB);
            if (Mathf.Abs(ecoB.z) > 1e-5f)
            {
                ecoB.z = 0f;
                Shader.SetGlobalVector(PropEcoTransitionFadeB, ecoB);
            }

            // 同步浮动原点偏移（所有真球叶节点与云/大气壳均挂在 _root 下使用 localPosition）
            Vector3 sphereCenterLocal = new Vector3(_genV6CoreX, -_genV6SphereRadiusM, _genV6CoreY);
            Vector3 sphereCenterView = sphereCenterLocal + viewOrigin;
            if (_genV6SphereTerrain != null)
            {
                _genV6SphereTerrain.SetViewOriginOffset(viewOrigin);
                _genV6SphereTerrain.SetVisible(true);
                UpdateExploredMaskTextureIfDirty(map, focus);
                _genV6SphereTerrain.SetCloudAltitudeM(cloudAltM);
                _genV6SphereTerrain.UpdateForCamera(activeCam, lodDetail);
            }

            float activeAgl = zoomSnap.IsValid ? zoomSnap.AltitudeAGL : 0f;
            if (activeCam != null)
            {
                float camDistC = Vector3.Distance(activeCam.transform.position, sphereCenterView);
                activeAgl = Mathf.Max(0f, camDistC - _genV6SphereRadiusM);
            }

            float dayFactor = Mathf.Clamp01(GameLogic.View.DayNightLighting.Brightness);
            Light sunLight = DayNightLighting.Sun != null ? DayNightLighting.Sun : RenderSettings.sun;
            Vector3 sunDir = sunLight != null ? -sunLight.transform.forward.normalized : new Vector3(-0.52f, 0.48f, 0.70f).normalized;
            Color sunColor = sunLight != null ? sunLight.color : new Color(1.0f, 0.96f, 0.89f, 1.0f);
            if (_genV6AtmoCloudRig != null)
            {
                _genV6AtmoCloudRig.SetViewOriginOffset(viewOrigin);
                _genV6AtmoCloudRig.SetVisible(true);
                _genV6AtmoCloudRig.UpdateForView(activeCam, sphereCenterView, _genV6SphereRadiusM, cloudAltM, dayFactor, sunDir, sunColor, 1f);
            }

            bool suspendOrbitSystems = activeAgl >= PresenterMaxAglM;
            BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.OrbitSpace, suspendOrbitSystems);
            BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.SetExternalSuspended(BinGames.TerrainVisual.GenV6.TerrainSuspendReason.OrbitSpace, suspendOrbitSystems);

            // 动态裁剪面与深空背景平滑过渡（高空可见完整 3D 星球与瑞利大气，低空保留天空盒）
            if (activeCam != null)
            {
                if (!_genV6OrbitHasSavedFarClip || _genV6OrbitFarClipCam != activeCam)
                {
                    RestoreCampaignOrbitFarClip();
                    _genV6OrbitFarClipCam = activeCam;
                    _genV6OrbitSavedFarClip = activeCam.farClipPlane;
                    _genV6OrbitSavedNearClip = activeCam.nearClipPlane;
                    _genV6OrbitHasSavedFarClip = true;
                }
                if (!_genV6OrbitHasSavedBgColor)
                {
                    _genV6OrbitSavedClearFlags = activeCam.clearFlags;
                    _genV6OrbitSavedBgColor = activeCam.backgroundColor;
                    _genV6OrbitHasSavedBgColor = true;
                }
                float wantNear = Mathf.Lerp(0.35f, 8.0f, Mathf.Clamp01((activeAgl - 30f) / 1500f));
                float wantFar = Mathf.Clamp(activeAgl + _genV6SphereRadiusM * 2.6f + 1600f, 2000f, 12000f);
                if (activeCam.nearClipPlane < wantNear - 0.02f || activeCam.nearClipPlane > wantNear + 0.02f)
                {
                    activeCam.nearClipPlane = wantNear;
                }
                if (activeCam.farClipPlane < wantFar)
                {
                    activeCam.farClipPlane = wantFar;
                }
            }

            float spaceBackdropT = SmoothStep01(240f, 650f, activeAgl);
            bool needSolidBackdrop = spaceBackdropT > 0.01f;

            // 轨道段（AGL >= 650m）开启绕真球 360° 自由公转拖拽与单击弧线俯冲落地
            if (_sphereOrbitActive && Application.isPlaying && activeCam != null && _genV6SphereTerrain != null)
            {
                UpdateOrbitalSphereInteraction(activeCam);
            }
            else
            {
                _orbitDragActive = false;
            }

            // 始终隐藏旧平面地形块网格与 FarRing，并开启 34 槽道具/水生/草海/生态道具球面投影
            _genV6Presenter.SetTerrainMeshHiddenForRealSphere(true);
            _genV6Presenter.SetSphereProjection(true, _genV6SphereRadiusM, _genV6CoreX, _genV6CoreY);

            if (suspendOrbitSystems)
            {
                _genV6Presenter.SetGroundRenderingSuspended(true);
                _ambientDust?.SetFade01(0f);
                if (_genV6Presenter.AmbientWindFx != null && _genV6Presenter.AmbientWindFx.enabled)
                {
                    _genV6Presenter.AmbientWindFx.enabled = false;
                }
                ApplyCampaignOrbitFog(activeAgl);
                if (activeCam != null)
                {
                    _genV6ZoomLod.ApplyCameraOverrides(activeCam);
                    if (needSolidBackdrop)
                    {
                        activeCam.clearFlags = CameraClearFlags.SolidColor;
                        activeCam.backgroundColor = Color.Lerp(_genV6OrbitSavedBgColor, OrbitalSpaceBgColor, spaceBackdropT);
                    }
                    else if (_genV6OrbitHasSavedBgColor)
                    {
                        activeCam.clearFlags = _genV6OrbitSavedClearFlags;
                        activeCam.backgroundColor = _genV6OrbitSavedBgColor;
                    }
                }
                return;
            }

            _genV6Presenter.SetGroundRenderingSuspended(false);
            _genV6Presenter.SyncCampaignWindow(
                state,
                map,
                focus,
                radius,
                normalizedTime01,
                Time.deltaTime,
                pollutionView,
                whiteTideRevealed,
                _root.transform,
                directionalSun: sunLight,
                buildAllImmediate: !Application.isPlaying);
            // 在 SyncCampaignWindow 之后覆盖雾与相机背景，防止 TerrainV6AtmosphereDriver 每帧将已淡出的线性雾墙/Skybox 刷回
            if (activeAgl <= FogFadeStartAglM + 5f)
            {
                CaptureCampaignOrbitFogBaseline();
            }
            ApplyCampaignOrbitFog(activeAgl);
            if (activeCam != null)
            {
                _genV6ZoomLod.ApplyCameraOverrides(activeCam);
                if (needSolidBackdrop)
                {
                    activeCam.clearFlags = CameraClearFlags.SolidColor;
                    activeCam.backgroundColor = Color.Lerp(_genV6OrbitSavedBgColor, OrbitalSpaceBgColor, spaceBackdropT);
                }
                else if (_genV6OrbitHasSavedBgColor)
                {
                    activeCam.clearFlags = _genV6OrbitSavedClearFlags;
                    activeCam.backgroundColor = _genV6OrbitSavedBgColor;
                }
            }
            // 再次确保全局曲率/dither 清零不被 Presenter 内旧路径覆盖
            Shader.SetGlobalVector(PropTerrainCurvatureParams, new Vector4(0f, 0f, 0f, _genV6SphereRadiusM));
            Vector4 ecoBAfter = Shader.GetGlobalVector(PropEcoTransitionFadeB);
            if (Mathf.Abs(ecoBAfter.z) > 1e-5f)
            {
                ecoBAfter.z = 0f;
                Shader.SetGlobalVector(PropEcoTransitionFadeB, ecoBAfter);
            }

            float ambientFade = zoomSnap.IsValid ? zoomSnap.AmbientFxFade01 : 1f;
            bool windAllowed = _gmWindFxOverride ?? (ambientFade > 0.01f);
            float dustFade = _gmWindFxOverride.HasValue ? (_gmWindFxOverride.Value ? ambientFade : 0f) : ambientFade;
            bool grassAllowed = _gmGrassOverride ?? true;
            bool ecoPropsAllowed = _gmEcoPropsOverride ?? true;

            if (_ambientDust != null)
            {
                _ambientDust.SetFade01(dustFade);
                if (dustFade > 0.005f)
                {
                    _ambientDust.Follow(new Vector3(focus.X, 0f, focus.Y), _genV6Presenter.Atmosphere.CurrentSnapshot.DaylightFactor01);
                }
            }
            if (_genV6Presenter.AmbientWindFx != null && _genV6Presenter.AmbientWindFx.enabled != windAllowed)
            {
                _genV6Presenter.AmbientWindFx.enabled = windAllowed;
            }
            if (activeCam != null && _genV6Presenter != null && _earthArtPack != null)
            {
                if (_genV6GrassStreamer == null)
                {
#if UNITY_EDITOR
                    if (_earthEcoPack == null)
                    {
                        _earthEcoPack = UnityEditor.AssetDatabase.LoadAssetAtPath<BinGames.TerrainVisual.GenV6.PlanetEcoPackV6>(
                            BinGames.TerrainVisual.GenV6.PlanetEcoPackV6.DefaultAssetPath);
                        _earthEcoPackOwnedByYoo = false;
                    }
#endif
                    if (_earthEcoPack != null && _earthEcologyProfile == null && _earthEcoPack.DefaultProfile != null)
                    {
                        _earthEcoPack.DefaultProfile.ClampAll();
                        var bDef = GameLogic.Terrain.TerrainEcologyProfileBridge.ToBlittable(_earthEcoPack.DefaultProfile);
                        BinGames.Sim.TerrainEcologyKit.TerrainEcologySharedParams.Set(in bDef);
                        GameLogic.Terrain.TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in bDef);
                    }
                    _genV6GrassStreamer = new GameLogic.Terrain.TerrainV6CameraGrassStreamer(_genV6Presenter.Context, _earthArtPack, _earthEcoPack, _genV6Presenter.Renderer.OriginOffset);
                    _genV6EcoPropStreamer = new GameLogic.Terrain.TerrainV6EcoPropStreamer(_genV6Presenter.Context, _earthArtPack, _earthEcoPack, _genV6Presenter.Renderer.OriginOffset);
                }
                if (!_ecologyExtensionsConfigured)
                {
                    _genV6Presenter.ConfigureEcologyExtensions(_earthArtPack, _earthEcoPack, activeCam.transform);
                    SyncAmbientWindFromEcology();
                    _ecologyExtensionsConfigured = true;
                }
                _genV6GrassStreamer?.SetSphereProjection(true, _genV6SphereRadiusM, _genV6CoreX, _genV6CoreY);
                _genV6EcoPropStreamer?.SetSphereProjection(true, _genV6SphereRadiusM, _genV6CoreX, _genV6CoreY);
                Vector3 focusWorldXZ = new Vector3(focus.X, 0f, focus.Y);
                if (ecoPropsAllowed)
                {
                    _genV6EcoPropStreamer?.UpdateWindow(activeCam, focusWorldXZ, radius, viewOrigin, buildAllImmediate: !Application.isPlaying, submitImmediate: true);
                }
                if (grassAllowed)
                {
                    _genV6GrassStreamer?.UpdateForCamera(activeCam, focusWorldXZ, viewOrigin, buildAllImmediate: !Application.isPlaying, submitImmediate: true);
                }
                _genV6Presenter.UpdateAquaticForCamera(activeCam, focusWorldXZ, buildAllImmediate: !Application.isPlaying, submitImmediate: true);

                // 零 GC 机甲压草倒伏与涉水尾迹同步（仅 Play 模式驱动 GPU 模拟）
                if (Application.isPlaying && (_gmWaterInteractOverride ?? true))
                {
                    SyncUnitTerrainInteractions(focusWorldXZ);
                }
            }

            // 观察态解耦（FGR-BASE-021）：障碍同步与模板刷新已统一移至纯模拟层（HomeValleyController.OpenCombat/SimStep），
            // 此处严禁调用 SyncActiveUnitObstacles 或 NavService.RefreshGenV6Obstacles，确保观察与无头逐比特一致。
            if (!_genV6Logged)
            {
                _genV6Logged = true;
                TEngine.Log.Info($"[GenV6Terrain] Active: seed={seed}, source={sourceId}, groundShader={_genV6Presenter.Renderer.GroundShaderNameLoaded}, waterShader={_genV6Presenter.Renderer.WaterShaderNameLoaded}, activeChunks={_genV6Presenter.ActiveChunkCount}");
            }
        }

        private static void UpdateExploredMaskTextureIfDirty(HomeGridMap map, GridCell focus)
        {
            if (_genV6SphereTerrain == null || map == null) return;
            bool needCreate = _exploredMaskTex == null;
            bool centerMoved = !needCreate &&
                               (Math.Abs((long)focus.X - _exploredMaskCenterX) > 64L ||
                                Math.Abs((long)focus.Y - _exploredMaskCenterZ) > 64L);
            if (!needCreate && map.ExploredRevision == _exploredMaskRevision && !centerMoved)
            {
                return;
            }
            if (needCreate)
            {
                _exploredMaskTex = new Texture2D(ExploredMaskSize, ExploredMaskSize, TextureFormat.R8, mipChain: false, linear: true)
                {
                    name = "PlanetExploredMaskR8",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.DontSave,
                };
                _exploredMaskBytes = new byte[ExploredMaskSize * ExploredMaskSize];
            }

            _exploredMaskRevision = map.ExploredRevision;
            _exploredMaskCenterX = focus.X;
            _exploredMaskCenterZ = focus.Y;

            float minX = _genV6CoreX - ExploredMaskHalfSpanM;
            float maxX = _genV6CoreX + ExploredMaskHalfSpanM;
            float minZ = _genV6CoreY - ExploredMaskHalfSpanM;
            float maxZ = _genV6CoreY + ExploredMaskHalfSpanM;
            float spanX = maxX - minX;
            float spanZ = maxZ - minZ;

            Array.Clear(_exploredMaskBytes, 0, _exploredMaskBytes.Length);
            ExploredAreaRecord[] areas = map.ExploredAreas;
            if (areas != null)
            {
                float invRes = 1f / (ExploredMaskSize - 1);
                for (int i = 0; i < areas.Length; i++)
                {
                    ExploredAreaRecord a = areas[i];
                    if (a == null || a.Radius <= 0) continue;
                    float feather = Mathf.Clamp(a.Radius * 0.25f, 10f, 38f);
                    float outerR = a.Radius + feather;
                    int pxMin = Mathf.Max(0, Mathf.FloorToInt(((a.CenterX - outerR - minX) / spanX) * (ExploredMaskSize - 1)));
                    int pxMax = Mathf.Min(ExploredMaskSize - 1, Mathf.CeilToInt(((a.CenterX + outerR - minX) / spanX) * (ExploredMaskSize - 1)));
                    int pyMin = Mathf.Max(0, Mathf.FloorToInt(((a.CenterY - outerR - minZ) / spanZ) * (ExploredMaskSize - 1)));
                    int pyMax = Mathf.Min(ExploredMaskSize - 1, Mathf.CeilToInt(((a.CenterY + outerR - minZ) / spanZ) * (ExploredMaskSize - 1)));
                    float outerR2 = outerR * outerR;
                    for (int py = pyMin; py <= pyMax; py++)
                    {
                        float wz = minZ + py * invRes * spanZ;
                        float dz = wz - a.CenterY;
                        int rowOffset = py * ExploredMaskSize;
                        for (int px = pxMin; px <= pxMax; px++)
                        {
                            float wx = minX + px * invRes * spanX;
                            float dx = wx - a.CenterX;
                            float d2 = dx * dx + dz * dz;
                            if (d2 >= outerR2) continue;
                            float d = Mathf.Sqrt(d2);
                            float v = 1f - SmoothStep01(a.Radius - feather * 0.4f, outerR, d);
                            byte bv = (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
                            if (bv > _exploredMaskBytes[rowOffset + px])
                            {
                                _exploredMaskBytes[rowOffset + px] = bv;
                            }
                        }
                    }
                }
            }

            _exploredMaskTex.LoadRawTextureData(_exploredMaskBytes);
            _exploredMaskTex.Apply(false, false);
            _genV6SphereTerrain.SetExploredMaskTexture(_exploredMaskTex, new Vector4(minX, minZ, maxX, maxZ));
        }

        private static void UpdateOrbitalSphereInteraction(Camera activeCam)
        {
            if (InputRouter.ModalUiOpen)
            {
                _orbitDragActive = false;
                return;
            }
            if (Input.GetMouseButtonDown(0))
            {
                _orbitDragActive = true;
                _orbitMouseDownPos = Input.mousePosition;
                _orbitLastMousePos = Input.mousePosition;
            }
            else if (_orbitDragActive && Input.GetMouseButton(0))
            {
                Vector3 delta = Input.mousePosition - _orbitLastMousePos;
                _orbitLastMousePos = Input.mousePosition;
                if (delta.sqrMagnitude > 0.01f)
                {
                    // 四元数无万向锁 360° 自由绕真球球心公转（左手系 cam.forward = -_sphereOrbitDir，与 TerrainV6LabViewer 一致）
                    Vector3 camRight = activeCam.transform.right;
                    Vector3 camUp = activeCam.transform.up;
                    const float degPerPx = 0.24f;
                    Quaternion dq = Quaternion.AngleAxis(delta.x * degPerPx, camUp) * Quaternion.AngleAxis(-delta.y * degPerPx, camRight);
                    _sphereOrbitDir = (dq * _sphereOrbitDir).normalized;
                    _sphereOrbitRight = (dq * _sphereOrbitRight);
                    _sphereOrbitRight -= _sphereOrbitDir * Vector3.Dot(_sphereOrbitRight, _sphereOrbitDir);
                    _sphereOrbitRight = _sphereOrbitRight.sqrMagnitude > 1e-4f ? _sphereOrbitRight.normalized : camRight;
                }
            }
            else if (_orbitDragActive && Input.GetMouseButtonUp(0))
            {
                _orbitDragActive = false;
                if ((Input.mousePosition - _orbitMouseDownPos).sqrMagnitude <= 36f && _genV6SphereTerrain != null)
                {
                    if (_genV6SphereTerrain.TryRaycastSurface(activeCam.ScreenPointToRay(Input.mousePosition), out _, out Vector2 landXZ, out _))
                    {
                        HandleCampaignDescentPrewarm(landXZ);
                        WorldView.PinPlanet(landXZ);
                        _sphereOrbitActive = false;
                        WorldView.Director.FocusStrategyOn(new Unity.Mathematics.float2(landXZ.x, landXZ.y));
                        WorldView.Director.SetStrategyAltitude(34f);
                    }
                }
            }
        }

        private static void CaptureCampaignOrbitFogBaseline()
        {
            _genV6OrbitSavedFogEnabled = RenderSettings.fog;
            _genV6OrbitSavedFogDensity = RenderSettings.fogDensity;
            _genV6OrbitSavedFogStart = RenderSettings.fogStartDistance;
            _genV6OrbitSavedFogEnd = RenderSettings.fogEndDistance;
            _genV6OrbitSavedFogColor = RenderSettings.fogColor;
            _genV6OrbitHasSavedFog = true;
        }

        /// <summary>直接随相机离地高度 AGL 120m -> 380m 平滑淡出 Unity 线性雾，彻底根治中空灰白雾墙。</summary>
        private static void ApplyCampaignOrbitFog(float altitudeAgl)
        {
            if (altitudeAgl > FogFadeStartAglM)
            {
                if (!_genV6OrbitHasSavedFog)
                {
                    CaptureCampaignOrbitFogBaseline();
                }
                float fadeT = SmoothStep01(FogFadeStartAglM, FogFadeEndAglM, altitudeAgl);
                float fogKeep = 1f - fadeT;
                RenderSettings.fog = _genV6OrbitSavedFogEnabled && fogKeep > 0.01f;
                RenderSettings.fogDensity = _genV6OrbitSavedFogDensity * fogKeep;
                RenderSettings.fogStartDistance = Mathf.Lerp(_genV6OrbitSavedFogStart, _genV6OrbitSavedFogStart + 1200f, fadeT);
                RenderSettings.fogEndDistance = Mathf.Lerp(_genV6OrbitSavedFogEnd, _genV6OrbitSavedFogEnd + 2400f, fadeT);
                RenderSettings.fogColor = Color.Lerp(_genV6OrbitSavedFogColor, OrbitalSpaceBgColor, fadeT);
            }
            else if (_genV6OrbitHasSavedFog)
            {
                RestoreCampaignOrbitFog();
            }
        }

        private static void RestoreCampaignOrbitFog()
        {
            if (!_genV6OrbitHasSavedFog) return;
            RenderSettings.fog = _genV6OrbitSavedFogEnabled;
            RenderSettings.fogDensity = _genV6OrbitSavedFogDensity;
            RenderSettings.fogStartDistance = _genV6OrbitSavedFogStart;
            RenderSettings.fogEndDistance = _genV6OrbitSavedFogEnd;
            RenderSettings.fogColor = _genV6OrbitSavedFogColor;
            _genV6OrbitHasSavedFog = false;
        }

        private static void RestoreCampaignOrbitFarClip()
        {
            RestoreCampaignOrbitFog();
            if (_genV6OrbitHasSavedFarClip && _genV6OrbitFarClipCam != null)
            {
                _genV6OrbitFarClipCam.farClipPlane = _genV6OrbitSavedFarClip;
                if (_genV6OrbitSavedNearClip > 0.01f)
                {
                    _genV6OrbitFarClipCam.nearClipPlane = _genV6OrbitSavedNearClip;
                }
                if (_genV6OrbitHasSavedBgColor)
                {
                    _genV6OrbitFarClipCam.clearFlags = _genV6OrbitSavedClearFlags;
                    _genV6OrbitFarClipCam.backgroundColor = _genV6OrbitSavedBgColor;
                }
            }
            _genV6OrbitFarClipCam = null;
            _genV6OrbitHasSavedFarClip = false;
            _genV6OrbitHasSavedBgColor = false;
        }

        private static void HandleCampaignDescentPrewarm(Vector2 landingXZ)
        {
            GameLogic.Terrain.TerrainV6GridSource src = _genV6Presenter?.Context?.Source;
            if (src == null) return;
            int cx = BinGames.Sim.TerrainGenV6.TerrainV6Math.FloorDiv(Mathf.FloorToInt(landingXZ.x), BinGames.Sim.TerrainGenV6.TerrainV6Const.ChunkSize);
            int cy = BinGames.Sim.TerrainGenV6.TerrainV6Math.FloorDiv(Mathf.FloorToInt(landingXZ.y), BinGames.Sim.TerrainGenV6.TerrainV6Const.ChunkSize);
            bool scheduled = false;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (src.TryPrefetchChunk(cx + dx, cy + dy))
                    {
                        scheduled = true;
                    }
                }
            }
            if (scheduled)
            {
                src.KickPrefetch();
            }
        }

        private static void PlaceMarkerOnPlanet(Transform t, float wx, float heightOffset, float wz, float yawDeg = 0f, bool applyYaw = false)
        {
            if (TryProjectToSphereSurface(wx, heightOffset, wz, out Vector3 vp, out Quaternion upRot))
            {
                t.position = vp;
                t.rotation = applyYaw ? upRot * Quaternion.Euler(0f, yawDeg, 0f) : upRot;
            }
            else
            {
                float y = SampleGroundY(wx, wz) + heightOffset;
                t.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(wx, y, wz));
                if (applyYaw) t.localRotation = Quaternion.Euler(0f, yawDeg, 0f);
                else t.rotation = Quaternion.identity;
            }
        }

        private static void PlaceDecalOnPlanet(Transform t, float wx, float heightOffset, float wz)
        {
            if (TryProjectToSphereSurface(wx, heightOffset, wz, out Vector3 vp, out Quaternion upRot))
            {
                t.position = vp;
                t.rotation = upRot * Quaternion.Euler(90f, 0f, 0f);
            }
            else
            {
                float y = SampleGroundY(wx, wz) + heightOffset;
                t.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(wx, y, wz));
                t.localRotation = Quaternion.Euler(90f, 0f, 0f);
            }
        }

        private static void SyncUnitTerrainInteractions(Vector3 focusWorld)
        {
            if (_genV6Presenter == null) return;
            var trampleSys = BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.EnsureInstance();
            trampleSys?.SetFocusWorldPos(new Vector2(focusWorld.x, focusWorld.z));

            int count = 0;
            var focusXZ = new Unity.Mathematics.double2(focusWorld.x, focusWorld.z);
            foreach (var site in Combat.CombatSites.All)
            {
                if (site == null || site.IsDisposed || site.Kernel == null) continue;
                int added = site.Kernel.CollectNearbyUnitsForTerrainInteract(
                    focusXZ, 56f, 20f, InteractUnitsScratch, count, InteractUnitsScratch.Length - count);
                count += added;
                if (count >= InteractUnitsScratch.Length) break;
            }

            Vector4 primaryPlayer = Vector4.zero;
            Vector3 originOff = _genV6Presenter.Renderer != null ? _genV6Presenter.Renderer.OriginOffset : Vector3.zero;
            float waterY = BinGames.Sim.TerrainGenV6.TerrainV6Const.DefaultWaterLevelY;

            for (int i = 0; i < count; i++)
            {
                var u = InteractUnitsScratch[i];
                float groundY = _genV6Presenter.SampleContinuousHeight(u.PosXZ.x, u.PosXZ.y);
                Vector3 wPos = new Vector3(u.PosXZ.x, groundY, u.PosXZ.y) + originOff;
                Vector3 vel3 = new Vector3(u.VelXZ.x, 0f, u.VelXZ.y);
                float r = Mathf.Clamp(u.RadiusM * 1.35f, 0.85f, 3.2f);
                float speed = Mathf.Sqrt(u.VelXZ.x * u.VelXZ.x + u.VelXZ.y * u.VelXZ.y);

                if (groundY <= waterY + 0.45f)
                {
                    float submergeDepth = Mathf.Clamp(waterY - groundY + 0.40f, 0.08f, 1.85f);
                    if (speed > 0.12f)
                    {
                        BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.PushCouplingBody(
                            wPos, r * 1.15f, Mathf.Clamp(speed * 0.28f, 0.32f, 1.35f), 0.62f, vel3,
                            submergeDepth, displacementFactor: 1.05f, isStaticObstacle: false);
                    }
                    else if (groundY < waterY + 0.08f)
                    {
                        // 涉水静止单位持续形成温和阻水微涟漪与绕流边界
                        BinGames.TerrainVisual.GenV6.TerrainWaterInteractSystem.PushCouplingBody(
                            wPos, r * 0.95f, 0.16f, 0.15f, Vector3.zero,
                            submergeDepth, displacementFactor: 0.85f, isStaticObstacle: true);
                    }
                }
                if (groundY > waterY + 0.10f)
                {
                    BinGames.TerrainVisual.GenV6.TerrainGrassTrampleSystem.PushTrample(
                        wPos, r, vel3, strength: 1.0f, flattenMult: 0.88f);
                }
                if (u.IsPlayer != 0 && primaryPlayer.w <= 0f)
                {
                    primaryPlayer = new Vector4(wPos.x, wPos.y, wPos.z, r * 1.15f);
                }
            }

            Shader.SetGlobalVector(PropGrassInteractWS, primaryPlayer);
        }
    }
}
