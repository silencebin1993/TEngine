// M3 / PL-VEH-03a / PL-VEH-08 独立车辆动力学与六足 VAT 测试跑道沙盒（仅编辑器，不进构建）。
// 程序生成与 MicroReliefSurfaceSampler.CreateCompositeLab() 毫米级对齐的四块大起伏地形
//（陡坡山脊 / 多级大阶梯 / 大波浪丘陵 / 交叉侧倾丘陵），每块并排部署全部 6 种玩家地面机动底盘（4 × 6 = 24 台），
// 同时保留南侧 120 台正式载具贴地悬挂压测区与东南侧 100 台 4-Submesh PBR 六足 VAT 展区（附 1 台静态对照机）；
// 所有生成物均带 HideFlags.DontSave。
using System;
using System.Collections.Generic;
using System.Text;
using BinGames.Presentation;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace BinGames.PresentationLab
{
    public enum LabCameraPreset
    {
        Overview = 0,
        CompositeTrack = 1,
        StepCloseUp = 2,
        VatLegion = 3,
        Stress120 = 4,
        VatCloseUp = 5,
        SteepSlopeView = 6,
        BigStepsView = 7,
        BigWaveView = 8,
        CrossMogulView = 9,
        WheelDeformCloseUp = 10,
        TrackDeformCloseUp = 11,
        SlopeStepsCloseUp = 12,
    }

    /// <summary>单台地形演示车的只读检查快照（供验证器与 HUD 读取）。</summary>
    public struct DemoChassisInfo
    {
        public int Key;
        public string Name;
        public string TerrainName;
        public int TerrainIndex;
        public string ChassisId;
        public int ChassisIndex;
        public bool UsingFormalAsset;
        public bool UsingSharedVatMaterials;
        public bool UsingIk;
        public float GroundOffsetY;
        public float HalfLength;
        public float HalfWidth;
        public float WorldX;
        public float WorldZ;
        public float GroundY;
        public float GroundPitchDeg;
        public float GroundRollDeg;
        public float UnderbodyClearance;
        public float MaxCompression;
        public float MaxExtension;
        public float MaxAxleAngleDeg;
        public float MaxTrackBeltDeform;
    }

    /// <summary>
    /// M3 车辆动力学测试跑道台子：场景中只保存本组件，所有地形网格、正式 3D 载具实例、灯光与相机均在运行时/编辑态生成并标记 DontSave。
    /// </summary>
    [ExecuteAlways]
    public sealed class VehicleDynamicsLabRig : MonoBehaviour
    {
        public const string VatMergedMeshAssetPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_vat_merged.asset";
        public const string VatMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_material.mat";
        public const string VatLegUpperMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_leg_upper.mat";
        public const string VatLegLowerMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_leg_lower.mat";
        public const string VatLegFootMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_leg_foot.mat";

        public const string WheeledPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab";
        public const string TrackedPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab";
        public const string HoverPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_hover_base/mch_player_hover_base.prefab";
        public const string BurrowPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_burrow_base/mch_player_burrow_base.prefab";
        public const string LeggedPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_base.prefab";
        public const string ColossusPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_colossus_base/mch_player_colossus_base.prefab";
        public const string DemoWeaponPrefabPath = "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_heavy_cannon_base/mch_player_heavy_cannon_base.prefab";

        public static readonly string[] VatMaterialAssetPaths =
        {
            VatMaterialAssetPath,
            VatLegUpperMaterialAssetPath,
            VatLegLowerMaterialAssetPath,
            VatLegFootMaterialAssetPath,
        };

        public const int StressUnitTargetCount = 120;
        public const int VatUnitTargetCount = 100;
        public const int LabTerrainCount = 4;
        public const int DemoChassisTypeCount = 6;
        public const int DemoVehicleTargetCount = LabTerrainCount * DemoChassisTypeCount;

        public const float LabTiltMaxPitchDeg = 30f;
        public const float LabTiltMaxRollDeg = 25f;

        public const float StressPadCenterX = -22f;
        public const float StressPadCenterZ = -33f;
        public const float StressPadSizeX = 58f;
        public const float StressPadSizeZ = 50f;

        public const float VatPadCenterX = 39f;
        public const float VatPadCenterZ = -32f;
        public const float VatPadSizeX = 42f;
        public const float VatPadSizeZ = 44f;

        private const int LaneDemoKeyBase = 50000;
        private const int StressKeyBase = 60000;
        private const float WheelRadius = 0.21f;
        private const float MaxSteerDeg = 28f;
        private const float HoverBaseClearanceY = 0.08f;
        private const float HoverBobAmplitudeY = 0.035f;
        private const float LaneDriveZMin = 2.5f;
        private const float LaneDriveZMax = 33.5f;
        // VAT v2 展区默认推进速率：1.38 m/周期 × (24 fps / 32 帧) = 1.035 m/s（维持原 1.333s/周期观感）
        private const float VatShowcaseWalkSpeed = 1.035f;
        // 与 UrpLeggedVatInstanced.shader 约定的全局锁相哨兵（speed < -99.0 时 p = frac(_VatPhase + _VatGlobalPhaseOffset)）
        private const float VatGlobalPhaseLockSentinel = -100f;
        private const float HudRefreshIntervalSeconds = 0.25f;
        private const float StressWakeDistance = 55f;
        private const float StressWakeDistanceSq = StressWakeDistance * StressWakeDistance;

        private const int TerrainSegX = 240;
        private const int TerrainSegZ = 300;

        private static readonly int VatPhasePropId = Shader.PropertyToID("_VatPhase");
        private static readonly int VatSpeedPropId = Shader.PropertyToID("_VatSpeed");
        private static readonly int VatGlobalPhaseOffsetPropId = Shader.PropertyToID("_VatGlobalPhaseOffset");
        // 正式 Prefab 遵循 +X 车头、+Y 上、+Z 左；绕 Y 轴 -90° 后对齐测试跑道 +Z 前进方向
        private static readonly Quaternion ModelForwardToPlusZ = Quaternion.Euler(0f, -90f, 0f);
        private static readonly Bounds StressPadBounds = new Bounds(
            new Vector3(StressPadCenterX, 1.0f, StressPadCenterZ),
            new Vector3(StressPadSizeX + 4f, 4.0f, StressPadSizeZ + 4f));

        private readonly struct PresetButtonSpec
        {
            public readonly Rect Rect;
            public readonly GUIContent Content;
            public readonly LabCameraPreset Preset;

            public PresetButtonSpec(float x, float y, float w, string label, LabCameraPreset preset)
            {
                Rect = new Rect(x, y, w, 24f);
                Content = new GUIContent(label);
                Preset = preset;
            }
        }

        private const float HudPanelX = 10f;
        private const float HudPanelY = 10f;
        private const float HudPanelW = 680f;
        private const float HudPanelH = 192f;
        private static readonly Rect HudPanelRect = new Rect(HudPanelX, HudPanelY, HudPanelW, HudPanelH);
        private static readonly Rect HudLabelRect = new Rect(HudPanelX + 10f, HudPanelY + 6f, HudPanelW - 20f, 88f);
        private static readonly Rect HudPauseBtnRect = new Rect(HudPanelX + 470f, HudPanelY + 128f, 68f, 24f);
        private static readonly Rect HudSlow025BtnRect = new Rect(HudPanelX + 542f, HudPanelY + 128f, 42f, 24f);
        private static readonly Rect HudSlow050BtnRect = new Rect(HudPanelX + 586f, HudPanelY + 128f, 40f, 24f);
        private static readonly Rect HudSlow100BtnRect = new Rect(HudPanelX + 628f, HudPanelY + 128f, 40f, 24f);
        private static readonly Color HudActivePresetColor = new Color(0.75f, 0.96f, 0.65f);
        private static readonly GUIContent HudPlayContent = new GUIContent("Play");
        private static readonly GUIContent HudPauseContent = new GUIContent("Pause");
        private static readonly GUIContent HudSlow025Content = new GUIContent("0.25");
        private static readonly GUIContent HudSlow050Content = new GUIContent("0.5");
        private static readonly GUIContent HudSlow100Content = new GUIContent("1.0");
        private static readonly PresetButtonSpec[] HudPresetButtons =
        {
            new PresetButtonSpec(HudPanelX + 10f, HudPanelY + 98f, 126f, "1 Overview", LabCameraPreset.Overview),
            new PresetButtonSpec(HudPanelX + 142f, HudPanelY + 98f, 126f, "2 Track4", LabCameraPreset.CompositeTrack),
            new PresetButtonSpec(HudPanelX + 274f, HudPanelY + 98f, 126f, "3 StepClose", LabCameraPreset.StepCloseUp),
            new PresetButtonSpec(HudPanelX + 406f, HudPanelY + 98f, 126f, "4 Vat100", LabCameraPreset.VatLegion),
            new PresetButtonSpec(HudPanelX + 538f, HudPanelY + 98f, 130f, "5 Stress120", LabCameraPreset.Stress120),
            new PresetButtonSpec(HudPanelX + 10f, HudPanelY + 128f, 92f, "6 VatClose", LabCameraPreset.VatCloseUp),
            new PresetButtonSpec(HudPanelX + 106f, HudPanelY + 128f, 86f, "7 Slope", LabCameraPreset.SteepSlopeView),
            new PresetButtonSpec(HudPanelX + 196f, HudPanelY + 128f, 86f, "8 Steps", LabCameraPreset.BigStepsView),
            new PresetButtonSpec(HudPanelX + 286f, HudPanelY + 128f, 86f, "9 Wave", LabCameraPreset.BigWaveView),
            new PresetButtonSpec(HudPanelX + 376f, HudPanelY + 128f, 86f, "0 Mogul", LabCameraPreset.CrossMogulView),
            new PresetButtonSpec(HudPanelX + 10f, HudPanelY + 158f, 148f, "- WheelDeform", LabCameraPreset.WheelDeformCloseUp),
            new PresetButtonSpec(HudPanelX + 164f, HudPanelY + 158f, 148f, "= TrackDeform", LabCameraPreset.TrackDeformCloseUp),
            new PresetButtonSpec(HudPanelX + 318f, HudPanelY + 158f, 148f, "\\ SlopeSteps", LabCameraPreset.SlopeStepsCloseUp),
        };

        private readonly struct TerrainSpec
        {
            public readonly string Name;
            public readonly float XMin;
            public readonly float XMax;
            public readonly Color Tint;
            public readonly bool IsStepLane;

            public float CenterX => 0.5f * (XMin + XMax);

            public TerrainSpec(string name, float xMin, float xMax, Color tint, bool isStepLane)
            {
                Name = name;
                XMin = xMin;
                XMax = xMax;
                Tint = tint;
                IsStepLane = isStepLane;
            }
        }

        private readonly struct ChassisSpec
        {
            public readonly string Id;
            public readonly string Label;
            public readonly string PrefabPath;
            public readonly VehicleArchetype Archetype;
            public readonly float LaneOffsetX;
            public readonly float HalfLength;
            public readonly float HalfWidth;
            public readonly float GroundOffsetY;
            public readonly bool IsHover;
            public readonly bool IsLeggedVat;
            public readonly bool MountWeapon;
            public readonly float BaseSpeed;

            public ChassisSpec(
                string id,
                string label,
                string prefabPath,
                VehicleArchetype archetype,
                float laneOffsetX,
                float halfLength,
                float halfWidth,
                float groundOffsetY,
                bool isHover,
                bool isLeggedVat,
                bool mountWeapon,
                float baseSpeed)
            {
                Id = id;
                Label = label;
                PrefabPath = prefabPath;
                Archetype = archetype;
                LaneOffsetX = laneOffsetX;
                HalfLength = halfLength;
                HalfWidth = halfWidth;
                GroundOffsetY = groundOffsetY;
                IsHover = isHover;
                IsLeggedVat = isLeggedVat;
                MountWeapon = mountWeapon;
                BaseSpeed = baseSpeed;
            }
        }

        private static readonly TerrainSpec[] TerrainSpecs =
        {
            // 地形 0：陡坡山脊（苔藓军绿）
            new TerrainSpec("SteepSlope", MicroReliefSurfaceSampler.LabSlopeXMin, MicroReliefSurfaceSampler.LabSlopeXMax, new Color(0.28f, 0.42f, 0.25f), false),
            // 地形 1：多级大阶梯（暖砂岩棕 + 6 条明黄阶缘警示条）
            new TerrainSpec("BigSteps", MicroReliefSurfaceSampler.LabStepsXMin, MicroReliefSurfaceSampler.LabStepsXMax, new Color(0.56f, 0.42f, 0.28f), true),
            // 地形 2：大波浪丘陵（深海钢蓝）
            new TerrainSpec("BigWave", MicroReliefSurfaceSampler.LabWaveXMin, MicroReliefSurfaceSampler.LabWaveXMax, new Color(0.22f, 0.38f, 0.52f), false),
            // 地形 3：交叉侧倾丘陵（陶土橙紫灰）
            new TerrainSpec("CrossMogul", MicroReliefSurfaceSampler.LabMogulXMin, MicroReliefSurfaceSampler.LabMogulXMax, new Color(0.50f, 0.33f, 0.38f), false),
        };

        // 6 种正式玩家地面底盘（尺寸取自各自 *_rig.json 与 VAT 合并网格 m_LocalAABB；所有本地 minY 均为 0.0m）
        // 在 30m 宽地形内按 6 条子跑道并排布置，相邻车体最小净距 >= 1.96m，边缘最小余量 >= 2.30m
        private static readonly ChassisSpec[] ChassisSpecs =
        {
            // 轮式：长 1.80m × 宽 1.51m × 高 0.69m，轮距 1.30m、轴距 1.32m，minY = 0.0m
            new ChassisSpec("mch_player_wheeled_base", "Wheeled", WheeledPrefabPath, VehicleArchetype.Wheel, MicroReliefSurfaceSampler.LabLaneOffset0, 0.90f, 0.755f, 0f, false, false, true, 2.7f),
            // 履带：长 1.95m × 宽 1.52m × 高 0.72m，minY = 0.0m
            new ChassisSpec("mch_player_tracked_base", "Tracked", TrackedPrefabPath, VehicleArchetype.Track, MicroReliefSurfaceSampler.LabLaneOffset1, 0.975f, 0.761f, 0f, false, false, true, 2.35f),
            // 掘进：长 2.51m × 宽 1.54m × 高 0.75m，minY = 0.0m
            new ChassisSpec("mch_player_burrow_base", "Burrow", BurrowPrefabPath, VehicleArchetype.Track, MicroReliefSurfaceSampler.LabLaneOffset2, 1.253f, 0.769f, 0f, false, false, true, 2.05f),
            // 悬浮：长 3.15m × 宽 2.48m × 高 0.74m，minY = 0.0m（基础抬升 0.08m，起伏振幅 0.035m <= 0.04m）
            new ChassisSpec("mch_player_hover_base", "Hover", HoverPrefabPath, VehicleArchetype.Hover, MicroReliefSurfaceSampler.LabLaneOffset3, 1.575f, 1.24f, 0f, true, false, true, 2.55f),
            // 六足 VAT：长 2.79m × 宽 3.28m × 高 1.17m，m_LocalAABB minY = 0.0m（4-Submesh 共享材质零克隆）
            new ChassisSpec("mch_player_legged_base", "Legged", LeggedPrefabPath, VehicleArchetype.Track, MicroReliefSurfaceSampler.LabLaneOffset4, 1.395f, 1.64f, 0f, false, true, false, 2.2f),
            // 巨像：长 2.80m × 宽 2.19m × 高 0.91m，minY = 0.0m
            new ChassisSpec("mch_player_colossus_base", "Colossus", ColossusPrefabPath, VehicleArchetype.Track, MicroReliefSurfaceSampler.LabLaneOffset5, 1.398f, 1.095f, 0f, false, false, true, 1.95f),
        };

        // 4 块地形 × 6 底盘初始错峰相位：保证首帧、45 帧及任意时刻都能同时看到爬坡、平台、阶梯、波峰波谷与显著侧倾
        private static readonly float[,] DemoPhaseTable =
        {
            // SteepSlope: 爬坡 [2,13]、山顶平台 [13,21]、陡降 [21,32]
            { 0.14f, 0.30f, 0.45f, 0.62f, 0.77f, 0.90f },
            // BigSteps: 上升沿 5.5/10.5/15.5、下降沿 21.5/26.5/31.5
            { 0.10f, 0.26f, 0.42f, 0.61f, 0.77f, 0.93f },
            // BigWave: 波长 9.0m，错开分布于多个波峰与波谷
            { 0.08f, 0.22f, 0.38f, 0.54f, 0.71f, 0.87f },
            // CrossMogul: 覆盖 z=8.75 / 13.25 / 17.75 / 22.25 / 26.75 等侧倾峰值带
            { 0.20f, 0.35f, 0.20f, 0.50f, 0.65f, 0.80f },
        };

        [Header("Simulation Controls")]
        public bool Paused;
        [Range(0.05f, 1f)] public float SlowMotion = 1f;
        public LabCameraPreset CameraPreset = LabCameraPreset.Overview;
        public bool ShowHud = true;

        public Camera LabCamera { get; private set; }
        public int TerrainCount => LabTerrainCount;
        public int LaneDemoVehicleCount => _laneDemos.Count;
        public int StressUnitCount { get; private set; }
        public int VatUnitCount { get; private set; }
        public bool VatUsingMergedAsset { get; private set; }
        public bool VatAllInstancesShareMaterials { get; private set; }
        public bool LaneLeggedUsingIk { get; private set; }
        public bool LaneDemosUsingFormalAssets { get; private set; }
        public bool StressZoneUsingFormalAssets { get; private set; }
        public Vector3 StressPadCenter => new Vector3(StressPadCenterX, 0f, StressPadCenterZ);
        public Vector3 VatPadCenter => new Vector3(VatPadCenterX, 0f, VatPadCenterZ);
        public Material SharedVatMaterial { get; private set; }
        public Material[] SharedVatMaterials { get; private set; } = Array.Empty<Material>();
        public Renderer[] VatRenderers { get; private set; } = Array.Empty<Renderer>();
        public VehicleGroundModule GroundModule { get; private set; }
        public float MaxDemoAbsPitchDeg { get; private set; }
        public float MaxDemoAbsRollDeg { get; private set; }
        public float MinDemoUnderbodyClearance { get; private set; }
        public float MaxDemoWheelCompression { get; private set; }
        public float MaxDemoWheelExtension { get; private set; }
        public float MaxDemoAxleAngleDeg { get; private set; }
        public float MaxDemoTrackBeltDeform { get; private set; }
        public IReadOnlyList<DemoChassisInfo> DemoChassisSummary => _demoSummary;

        private Transform _content;
        private Mesh _vatMergedMesh;
        private readonly List<Mesh> _ownedMeshes = new List<Mesh>(24);
        private readonly List<Object> _ownedAssets = new List<Object>(24);
        private readonly List<DemoVehicle> _laneDemos = new List<DemoVehicle>(DemoVehicleTargetCount);
        private readonly List<DemoChassisInfo> _demoSummary = new List<DemoChassisInfo>(DemoVehicleTargetCount);
        private readonly List<DemoVehicle> _stressVehicles = new List<DemoVehicle>(StressUnitTargetCount);
        private readonly List<Renderer> _laneVatRenderers = new List<Renderer>(LabTerrainCount);
        private float[] _vatPhases = Array.Empty<float>();
        private float _vatGlobalPhase;
        private MaterialPropertyBlock _mpb;
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private bool _stressWasSleeping;
        private double _simSeconds;
        private long _simTicks;
        private bool _moduleRegistered;
        private bool _prevVehGroundEnabled;
        private LabCameraPreset _appliedPreset = (LabCameraPreset)(-1);
        private readonly StringBuilder _hudSb = new StringBuilder(512);
        private readonly GUIContent _hudContent = new GUIContent(string.Empty);
        private GUISkin _hudCachedSkin;
        private GUIStyle _hudBoxStyle;
        private GUIStyle _hudLabelStyle;
        private GUIStyle _hudButtonStyle;
        private double _nextHudRefreshUnscaledTime;
        private bool _hudDirty = true;
        private bool _hudLastPaused;
        private float _hudLastSlowMo = -1f;
        private LabCameraPreset _hudLastPreset = (LabCameraPreset)(-1);
        private int _hudLastDemoCount = -1;
        private int _hudLastStressCount = -1;
        private int _hudLastVatCount = -1;
        private string _hudText = string.Empty;

        private struct WheelPart
        {
            public Transform Node;
            public Quaternion BaseRot;
            public float Radius;
            public float RollDeg;
            public bool IsFront;
            public bool IsTrackWheel;
        }

        private struct BeltPart
        {
            public Renderer Renderer;
            public float TileLength;
            public float Scroll;
        }

        private struct SpinnerPart
        {
            public Transform Node;
            public Quaternion BaseRot;
        }

        private sealed class DemoVehicle
        {
            public int Key;
            public string Name;
            public string TerrainName;
            public int TerrainIndex;
            public string ChassisId;
            public int ChassisIndex;
            public bool UsingFormalAsset;
            public bool UsingSharedVatMaterials;
            public bool UsingIk;
            public float GroundOffsetY;
            public float HalfLength;
            public float HalfWidth;
            public Transform Root;
            public Transform BodyPivot;
            public Transform ModelNode;
            public Renderer VatRenderer;
            public WheelPart[] Wheels;
            public BeltPart[] Belts;
            public SpinnerPart[] Spinners;
            public Transform[] Thrusters;
            public Quaternion[] ThrusterBaseRots;
            public VehicleArchetype Archetype;
            public bool IsHover;
            public bool IsLeggedVat;
            public float LaneX;
            public float ZMin;
            public float ZMax;
            public float Speed;
            public float Phase;
            public float VatPhase;
            public float PrevZ;
            public float CurrentSignedSpeed;
            public float SpinAngleDeg;
            public ChassisDeformationRig DeformRig;
            public bool HasPositionOverride;
            public float OverrideZ;
        }

        private void OnEnable()
        {
            // OnGUI 全部使用固定 Rect，关闭 GUILayout 立砍每帧整趟 EventType.Layout 开销
            useGUILayout = false;
            if (_content == null)
            {
                Build();
            }
        }

        private void OnDisable()
        {
            ResetVatGlobalPhaseOffset();
            TeardownModule();
            if (gameObject.activeInHierarchy)
            {
                Clear();
            }
        }

        private void OnDestroy()
        {
            ResetVatGlobalPhaseOffset();
            TeardownModule();
            Clear();
        }

        private void Update()
        {
            if (_appliedPreset != CameraPreset && LabCamera != null)
            {
                ApplyCameraPreset(CameraPreset);
            }

            if (!Application.isPlaying)
            {
                return;
            }

            StepSimulation(Time.unscaledDeltaTime);
        }

        /// <summary>幂等构建全部 4 块大起伏地形、24 台正式地面底盘演示车、120 台压测车与 100 台 4 材质六足 VAT 展区。</summary>
        public void Build()
        {
            Clear();
            _mpb ??= new MaterialPropertyBlock();

            _content = CreateDontSaveObject("[VehicleDynamicsLabContent]", transform).transform;
            SetupCameraAndLighting();
            EnsureVatAssetsLoaded();
            BuildReferenceGrid();
            BuildCompositeTrackMeshes();
            BuildLaneDemoVehicles();
            BuildStress120Zone();
            BuildVat100Showcase();
            VatAllInstancesShareMaterials = CheckVatMaterialSharing();

            EnsureGroundModule(MicroReliefSurfaceSampler.CreateCompositeLab());
            ApplyCameraPreset(CameraPreset);
            InitializeVat100PropertyBlocks();
            StepSimulation(0f);
            RefreshHudTextIfNeeded(force: true);
        }

        /// <summary>销毁全部程序生成物与临时网格，释放注册表中的台子车辆。</summary>
        public void Clear()
        {
            UnregisterLabVehicles();
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                _laneDemos[i].DeformRig?.Dispose();
                _laneDemos[i].DeformRig = null;
            }
            if (_content != null)
            {
                Kill(_content.gameObject);
            }
            for (int i = 0; i < _ownedMeshes.Count; i++)
            {
                if (_ownedMeshes[i] != null)
                {
                    Kill(_ownedMeshes[i]);
                }
            }
            _ownedMeshes.Clear();
            for (int i = 0; i < _ownedAssets.Count; i++)
            {
                if (_ownedAssets[i] != null)
                {
                    Kill(_ownedAssets[i]);
                }
            }
            _ownedAssets.Clear();
            _laneDemos.Clear();
            _demoSummary.Clear();
            _stressVehicles.Clear();
            _laneVatRenderers.Clear();
            VatRenderers = Array.Empty<Renderer>();
            _vatPhases = Array.Empty<float>();
            ResetVatGlobalPhaseOffset();
            _stressWasSleeping = false;
            _hudDirty = true;
            _nextHudRefreshUnscaledTime = 0d;
            _hudLastSlowMo = -1f;
            _hudLastPreset = (LabCameraPreset)(-1);
            _hudLastDemoCount = -1;
            _hudLastStressCount = -1;
            _hudLastVatCount = -1;
            _hudCachedSkin = null;
            _hudBoxStyle = null;
            _hudLabelStyle = null;
            _hudButtonStyle = null;
            _vatMergedMesh = null;
            SharedVatMaterial = null;
            SharedVatMaterials = Array.Empty<Material>();
            VatUsingMergedAsset = false;
            VatAllInstancesShareMaterials = false;
            LaneLeggedUsingIk = false;
            LaneDemosUsingFormalAssets = false;
            StressZoneUsingFormalAssets = false;
            StressUnitCount = 0;
            VatUnitCount = 0;
            MaxDemoAbsPitchDeg = 0f;
            MaxDemoAbsRollDeg = 0f;
            MinDemoUnderbodyClearance = 0f;
            MaxDemoWheelCompression = 0f;
            MaxDemoWheelExtension = 0f;
            MaxDemoAxleAngleDeg = 0f;
            MaxDemoTrackBeltDeform = 0f;
            LabCamera = null;
            _content = null;
            _appliedPreset = (LabCameraPreset)(-1);
        }

        /// <summary>手动推进一帧模拟（供 Play 与批量离屏截图确定性驱动）。</summary>
        public void StepSimulation(float realDt)
        {
            float clampedReal = Mathf.Clamp(realDt, 0f, 0.1f);
            float gameDt = Paused ? 0f : clampedReal * Mathf.Clamp(SlowMotion, 0.05f, 1f);
            _simSeconds += gameDt;
            _simTicks = (long)Math.Floor(_simSeconds * 60.0);
            float alpha = (float)(_simSeconds * 60.0 - _simTicks);

            UpdateLaneDemos(gameDt);
            UpdateStressVehicles(gameDt);
            UpdateVat100Showcase(gameDt);

            bool anyLeggedIk = false;
            if (GroundModule != null && _moduleRegistered)
            {
                var frame = new PresentationFrame(clampedReal, gameDt, _simTicks / 60.0, _simTicks, alpha,
                    Paused, true, "vehicle_lab", LabCamera, 1f, SlowMotion, _simSeconds);
                GroundModule.Tick(frame);

                MicroReliefSurfaceSampler activeSampler = GroundModule.ActiveSampler;
                for (int i = 0; i < _laneDemos.Count; i++)
                {
                    DemoVehicle v = _laneDemos[i];
                    if (v.UsingIk)
                    {
                        anyLeggedIk = true;
                        LeggedIkGaitSystem.SetKinematicInput(
                            v.Key,
                            v.Root.position,
                            v.Root.rotation,
                            new float3(0f, 0f, v.CurrentSignedSpeed),
                            0f);
                    }
                    else
                    {
                        v.DeformRig?.Update(gameDt, in activeSampler);
                    }
                }
            }
            else
            {
                for (int i = 0; i < _laneDemos.Count; i++)
                {
                    DemoVehicle v = _laneDemos[i];
                    if (v.UsingIk)
                    {
                        anyLeggedIk = true;
                        LeggedIkGaitSystem.SetKinematicInput(
                            v.Key,
                            v.Root.position,
                            v.Root.rotation,
                            new float3(0f, 0f, v.CurrentSignedSpeed),
                            0f);
                    }
                }
            }

            if (anyLeggedIk)
            {
                LeggedIkGaitSystem.StepAll(gameDt);
            }

            RefreshDemoTelemetry();
            RefreshHudTextIfNeeded(force: false);
        }

        /// <summary>将指定地形×底盘的演示车临时定位到指定世界 Z（供离屏特写拍图稳定压石/阶梯，不污染正常 Play 循环）。</summary>
        public bool SnapDemoVehicleZ(int terrainIndex, int chassisIndex, float zWorld, bool freezePosition = true)
        {
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                DemoVehicle v = _laneDemos[i];
                if (v.TerrainIndex == terrainIndex && v.ChassisIndex == chassisIndex)
                {
                    v.HasPositionOverride = freezePosition;
                    v.OverrideZ = zWorld;
                    v.PrevZ = zWorld;
                    if (v.Root != null)
                    {
                        v.Root.localPosition = new Vector3(v.LaneX, 0f, zWorld);
                    }
                    return true;
                }
            }
            return false;
        }

        /// <summary>解除全部临时车辆定位覆盖，恢复正常往返行驶。</summary>
        public void ClearDemoPositionOverrides()
        {
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                _laneDemos[i].HasPositionOverride = false;
            }
        }

        /// <summary>将相机贴地动态对准 3 个底盘形变特写机位之一；targetVehicleIndex &lt; 0 时自动匹配默认示范车。</summary>
        public void SnapCameraToDeformPreset(LabCameraPreset preset, int targetVehicleIndex = -1)
        {
            CameraPreset = preset;
            _appliedPreset = preset;
            if (LabCamera == null)
            {
                return;
            }

            MicroReliefSurfaceSampler sampler = GroundModule != null ? GroundModule.ActiveSampler : MicroReliefSurfaceSampler.CreateCompositeLab();
            switch (preset)
            {
                case LabCameraPreset.WheelDeformCloseUp:
                {
                    DemoVehicle v = FindDemoVehicle(targetVehicleIndex, 0, 0);
                    Vector3 basePos = v != null && v.Root != null ? v.Root.position : new Vector3(-59.6f, 0f, 15.50f);
                    sampler.SampleSurface(new float2(basePos.x, basePos.z), out float gy, out _);
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 34f;
                    LabCamera.transform.position = new Vector3(basePos.x + 2.85f, gy + 0.72f, basePos.z - 0.85f);
                    LabCamera.transform.LookAt(new Vector3(basePos.x + 0.10f, gy + 0.42f, basePos.z + 0.05f), Vector3.up);
                    break;
                }
                case LabCameraPreset.TrackDeformCloseUp:
                {
                    DemoVehicle v = FindDemoVehicle(targetVehicleIndex, 0, 1);
                    Vector3 basePos = v != null && v.Root != null ? v.Root.position : new Vector3(-55.1f, 0f, 18.12f);
                    sampler.SampleSurface(new float2(basePos.x, basePos.z), out float gy, out _);
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 34f;
                    LabCamera.transform.position = new Vector3(basePos.x + 2.95f, gy + 0.62f, basePos.z - 0.55f);
                    LabCamera.transform.LookAt(new Vector3(basePos.x + 0.15f, gy + 0.40f, basePos.z), Vector3.up);
                    break;
                }
                case LabCameraPreset.SlopeStepsCloseUp:
                {
                    float slopeCenterX = 0.5f * (MicroReliefSurfaceSampler.LabSlopeXMin + MicroReliefSurfaceSampler.LabSlopeXMax);
                    sampler.SampleSurface(new float2(slopeCenterX, 9.5f), out float gyMid, out _);
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 38f;
                    LabCamera.transform.position = new Vector3(slopeCenterX + 16.5f, gyMid + 4.8f, 3.8f);
                    LabCamera.transform.LookAt(new Vector3(slopeCenterX - 3.0f, gyMid + 0.35f, 10.6f), Vector3.up);
                    break;
                }
            }
        }

        private DemoVehicle FindDemoVehicle(int explicitIndex, int terrainIndex, int chassisIndex)
        {
            if (explicitIndex >= 0 && explicitIndex < _laneDemos.Count)
            {
                return _laneDemos[explicitIndex];
            }
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                if (_laneDemos[i].TerrainIndex == terrainIndex && _laneDemos[i].ChassisIndex == chassisIndex)
                {
                    return _laneDemos[i];
                }
            }
            return _laneDemos.Count > 0 ? _laneDemos[0] : null;
        }

        /// <summary>切换预设机位。</summary>
        public void ApplyCameraPreset(LabCameraPreset preset)
        {
            CameraPreset = preset;
            _appliedPreset = preset;
            if (LabCamera == null)
            {
                return;
            }

            switch (preset)
            {
                case LabCameraPreset.Overview:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 46f;
                    LabCamera.transform.position = new Vector3(0f, 84f, -108f);
                    LabCamera.transform.LookAt(new Vector3(0f, 0.5f, -6f));
                    break;
                case LabCameraPreset.CompositeTrack:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 46f;
                    LabCamera.transform.position = new Vector3(0f, 34f, -50f);
                    LabCamera.transform.LookAt(new Vector3(0f, 1.0f, 17f));
                    break;
                case LabCameraPreset.StepCloseUp:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 36f;
                    LabCamera.transform.position = new Vector3(2.0f, 6.2f, 2.5f);
                    LabCamera.transform.LookAt(new Vector3(-16.0f, 0.7f, 13.5f));
                    break;
                case LabCameraPreset.VatLegion:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(VatPadCenterX, 24f, VatPadCenterZ - 40f);
                    LabCamera.transform.LookAt(new Vector3(VatPadCenterX, 0.6f, VatPadCenterZ + 1f));
                    break;
                case LabCameraPreset.Stress120:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 44f;
                    LabCamera.transform.position = new Vector3(StressPadCenterX, 38f, StressPadCenterZ - 51f);
                    LabCamera.transform.LookAt(new Vector3(StressPadCenterX, 0.5f, StressPadCenterZ));
                    break;
                case LabCameraPreset.VatCloseUp:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 34f;
                    LabCamera.transform.position = new Vector3(22.8f, 3.0f, -55.2f);
                    LabCamera.transform.LookAt(new Vector3(22.8f, 0.65f, -48.2f));
                    break;
                case LabCameraPreset.SteepSlopeView:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(-20.0f, 14.5f, -5.0f);
                    LabCamera.transform.LookAt(new Vector3(-48.0f, 1.5f, 17.5f));
                    break;
                case LabCameraPreset.BigStepsView:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(7.0f, 12.0f, -6.0f);
                    LabCamera.transform.LookAt(new Vector3(-16.0f, 0.7f, 18.0f));
                    break;
                case LabCameraPreset.BigWaveView:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(41.0f, 10.5f, -5.0f);
                    LabCamera.transform.LookAt(new Vector3(16.0f, 0.7f, 17.5f));
                    break;
                case LabCameraPreset.CrossMogulView:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(73.0f, 10.0f, -4.0f);
                    LabCamera.transform.LookAt(new Vector3(48.0f, 0.8f, 16.5f));
                    break;
                case LabCameraPreset.WheelDeformCloseUp:
                case LabCameraPreset.TrackDeformCloseUp:
                case LabCameraPreset.SlopeStepsCloseUp:
                    SnapCameraToDeformPreset(preset);
                    break;
            }
        }

        private void OnGUI()
        {
            if (!Application.isPlaying || !ShowHud)
            {
                return;
            }

            Event evt = Event.current;
            EventType type = evt.type;
            if (type == EventType.KeyDown)
            {
                bool handled = true;
                switch (evt.keyCode)
                {
                    case KeyCode.Alpha1: ApplyCameraPreset(LabCameraPreset.Overview); break;
                    case KeyCode.Alpha2: ApplyCameraPreset(LabCameraPreset.CompositeTrack); break;
                    case KeyCode.Alpha3: ApplyCameraPreset(LabCameraPreset.StepCloseUp); break;
                    case KeyCode.Alpha4: ApplyCameraPreset(LabCameraPreset.VatLegion); break;
                    case KeyCode.Alpha5: ApplyCameraPreset(LabCameraPreset.Stress120); break;
                    case KeyCode.Alpha6: ApplyCameraPreset(LabCameraPreset.VatCloseUp); break;
                    case KeyCode.Alpha7: ApplyCameraPreset(LabCameraPreset.SteepSlopeView); break;
                    case KeyCode.Alpha8: ApplyCameraPreset(LabCameraPreset.BigStepsView); break;
                    case KeyCode.Alpha9: ApplyCameraPreset(LabCameraPreset.BigWaveView); break;
                    case KeyCode.Alpha0: ApplyCameraPreset(LabCameraPreset.CrossMogulView); break;
                    case KeyCode.Minus: ApplyCameraPreset(LabCameraPreset.WheelDeformCloseUp); break;
                    case KeyCode.Equals: ApplyCameraPreset(LabCameraPreset.TrackDeformCloseUp); break;
                    case KeyCode.Backslash: ApplyCameraPreset(LabCameraPreset.SlopeStepsCloseUp); break;
                    case KeyCode.P: Paused = !Paused; break;
                    case KeyCode.H: ShowHud = !ShowHud; break;
                    default: handled = false; break;
                }
                if (handled)
                {
                    _hudDirty = true;
                    evt.Use();
                }
                return;
            }

            // 仅处理重绘与鼠标点击/抬起/拖拽，彻底跳过 MouseMove / Used / ScrollWheel / Ignore
            bool isRepaint = type == EventType.Repaint;
            if (!isRepaint && type != EventType.MouseDown && type != EventType.MouseUp && type != EventType.MouseDrag)
            {
                return;
            }
            if (!isRepaint && GUIUtility.hotControl == 0 && !HudPanelRect.Contains(evt.mousePosition))
            {
                return;
            }

            EnsureHudStyles();
            if (_hudDirty)
            {
                RefreshHudTextIfNeeded(force: true);
            }

            GUI.Box(HudPanelRect, GUIContent.none, _hudBoxStyle);
            GUI.Label(HudLabelRect, _hudContent, _hudLabelStyle);

            Color prevColor = GUI.color;
            for (int i = 0; i < HudPresetButtons.Length; i++)
            {
                ref readonly PresetButtonSpec btn = ref HudPresetButtons[i];
                bool active = CameraPreset == btn.Preset;
                if (active)
                {
                    GUI.color = HudActivePresetColor;
                }
                if (GUI.Button(btn.Rect, btn.Content, _hudButtonStyle))
                {
                    ApplyCameraPreset(btn.Preset);
                    _hudDirty = true;
                }
                if (active)
                {
                    GUI.color = prevColor;
                }
            }

            if (GUI.Button(HudPauseBtnRect, Paused ? HudPlayContent : HudPauseContent, _hudButtonStyle))
            {
                Paused = !Paused;
                _hudDirty = true;
            }
            if (GUI.Button(HudSlow025BtnRect, HudSlow025Content, _hudButtonStyle))
            {
                SlowMotion = 0.25f;
                _hudDirty = true;
            }
            if (GUI.Button(HudSlow050BtnRect, HudSlow050Content, _hudButtonStyle))
            {
                SlowMotion = 0.5f;
                _hudDirty = true;
            }
            if (GUI.Button(HudSlow100BtnRect, HudSlow100Content, _hudButtonStyle))
            {
                SlowMotion = 1.0f;
                _hudDirty = true;
            }
        }

        private void EnsureHudStyles()
        {
            GUISkin skin = GUI.skin;
            if (_hudCachedSkin == skin && _hudBoxStyle != null)
            {
                return;
            }
            _hudCachedSkin = skin;
            _hudBoxStyle = skin.box;
            _hudLabelStyle = skin.label;
            _hudButtonStyle = skin.button;
        }

        private void RefreshHudTextIfNeeded(bool force)
        {
            if (!Application.isPlaying)
            {
                return;
            }
            if (!ShowHud)
            {
                _hudDirty = true;
                return;
            }

            bool stateChanged = _hudDirty
                || _hudLastPaused != Paused
                || Mathf.Abs(_hudLastSlowMo - SlowMotion) > 1e-4f
                || _hudLastPreset != CameraPreset
                || _hudLastDemoCount != LaneDemoVehicleCount
                || _hudLastStressCount != StressUnitCount
                || _hudLastVatCount != VatUnitCount;

            double now = Time.unscaledTimeAsDouble;
            if (!force && !stateChanged && now < _nextHudRefreshUnscaledTime)
            {
                return;
            }

            _nextHudRefreshUnscaledTime = now + HudRefreshIntervalSeconds;
            _hudDirty = false;
            _hudLastPaused = Paused;
            _hudLastSlowMo = SlowMotion;
            _hudLastPreset = CameraPreset;
            _hudLastDemoCount = LaneDemoVehicleCount;
            _hudLastStressCount = StressUnitCount;
            _hudLastVatCount = VatUnitCount;

            StringBuilder sb = _hudSb;
            sb.Clear();
            sb.Append("M3 Vehicle Dynamics Lab (4 Terrains x 6 Chassis = ");
            AppendInt(sb, LaneDemoVehicleCount);
            sb.Append(")\nPaused=");
            sb.Append(Paused ? "True" : "False");
            sb.Append("  SlowMo=");
            AppendFixed(sb, SlowMotion, 2);
            sb.Append("  Preset=");
            sb.Append(GetPresetDisplayName(CameraPreset));
            sb.Append("  SimTime=");
            AppendFixed(sb, _simSeconds, 2);
            sb.Append("s\nTiltLimit=");
            AppendFixed(sb, LabTiltMaxPitchDeg, 0);
            sb.Append('/');
            AppendFixed(sb, LabTiltMaxRollDeg, 0);
            sb.Append(" deg  Max|P|=");
            AppendFixed(sb, MaxDemoAbsPitchDeg, 1);
            sb.Append("  Max|R|=");
            AppendFixed(sb, MaxDemoAbsRollDeg, 1);
            sb.Append("  MinClr=");
            AppendFixed(sb, MinDemoUnderbodyClearance, 3);
            sb.Append("m\nDeform: WComp=");
            AppendFixed(sb, MaxDemoWheelCompression, 3);
            sb.Append("m WExt=");
            AppendFixed(sb, MaxDemoWheelExtension, 3);
            sb.Append("m Axle=");
            AppendFixed(sb, MaxDemoAxleAngleDeg, 1);
            sb.Append("deg Belt=");
            AppendFixed(sb, MaxDemoTrackBeltDeform, 3);
            sb.Append("m\nGroundJobs=");
            AppendInt(sb, GroundModule?.LastJobCount ?? 0);
            sb.Append("  Stress=");
            AppendInt(sb, StressUnitCount);
            sb.Append(" (Formal=");
            sb.Append(StressZoneUsingFormalAssets ? "True" : "False");
            sb.Append(")  VAT=");
            AppendInt(sb, VatUnitCount);
            sb.Append(" (Shared=");
            sb.Append(VatAllInstancesShareMaterials ? "True" : "False");
            sb.Append(')');

            _hudText = sb.ToString();
            _hudContent.text = _hudText;
        }

        private static string GetPresetDisplayName(LabCameraPreset preset)
        {
            switch (preset)
            {
                case LabCameraPreset.Overview: return "Overview";
                case LabCameraPreset.CompositeTrack: return "CompositeTrack";
                case LabCameraPreset.StepCloseUp: return "StepCloseUp";
                case LabCameraPreset.VatLegion: return "VatLegion";
                case LabCameraPreset.Stress120: return "Stress120";
                case LabCameraPreset.VatCloseUp: return "VatCloseUp";
                case LabCameraPreset.SteepSlopeView: return "SteepSlopeView";
                case LabCameraPreset.BigStepsView: return "BigStepsView";
                case LabCameraPreset.BigWaveView: return "BigWaveView";
                case LabCameraPreset.CrossMogulView: return "CrossMogulView";
                case LabCameraPreset.WheelDeformCloseUp: return "WheelDeformCloseUp";
                case LabCameraPreset.TrackDeformCloseUp: return "TrackDeformCloseUp";
                case LabCameraPreset.SlopeStepsCloseUp: return "SlopeStepsCloseUp";
                default: return "Unknown";
            }
        }

        private static void AppendInt(StringBuilder sb, long value)
        {
            if (value < 0)
            {
                sb.Append('-');
                if (value == long.MinValue)
                {
                    sb.Append("9223372036854775808");
                    return;
                }
                value = -value;
            }
            if (value == 0)
            {
                sb.Append('0');
                return;
            }
            int start = sb.Length;
            while (value > 0)
            {
                sb.Append((char)('0' + (value % 10)));
                value /= 10;
            }
            int end = sb.Length - 1;
            while (start < end)
            {
                char tmp = sb[start];
                sb[start] = sb[end];
                sb[end] = tmp;
                start++;
                end--;
            }
        }

        private static void AppendFixed(StringBuilder sb, double value, int decimals)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                sb.Append('0');
                return;
            }
            long scale = decimals <= 0 ? 1L : (decimals == 1 ? 10L : (decimals == 2 ? 100L : 1000L));
            long scaled = (long)Math.Round(value * scale, MidpointRounding.AwayFromZero);
            if (scaled < 0)
            {
                sb.Append('-');
                scaled = -scaled;
            }
            AppendInt(sb, scaled / scale);
            if (decimals <= 0)
            {
                return;
            }
            sb.Append('.');
            long frac = scaled % scale;
            if (decimals == 3 && frac < 100) sb.Append('0');
            if (decimals >= 2 && frac < 10) sb.Append('0');
            AppendInt(sb, frac);
        }

        private void EnsureGroundModule(MicroReliefSurfaceSampler sampler)
        {
            if (GroundModule == null)
            {
                GroundModule = new VehicleGroundModule();
            }
            GroundModule.SetActiveSampler(sampler);
            GroundModule.SetTiltLimits(LabTiltMaxPitchDeg, LabTiltMaxRollDeg);
            if (!_moduleRegistered)
            {
                _prevVehGroundEnabled = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
                GroundModule.OnEnable();
                _moduleRegistered = true;
            }
        }

        private void TeardownModule()
        {
            if (_moduleRegistered)
            {
                GroundModule?.ResetTiltLimits();
                GroundModule?.OnDisable();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, _prevVehGroundEnabled);
                _moduleRegistered = false;
            }
            GroundModule = null;
        }

        private void UnregisterLabVehicles()
        {
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                if (_laneDemos[i].UsingIk)
                {
                    LeggedIkGaitSystem.Unregister(_laneDemos[i].Key, this);
                }
                VehicleGroundSystem.Unregister(_laneDemos[i].Key, this);
            }
            for (int i = 0; i < _stressVehicles.Count; i++)
            {
                VehicleGroundSystem.Unregister(_stressVehicles[i].Key, this);
            }
        }

        private void EnsureVatAssetsLoaded()
        {
            _vatMergedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(VatMergedMeshAssetPath);
            var mats = new Material[VatMaterialAssetPaths.Length];
            bool allMatsLoaded = true;
            for (int m = 0; m < VatMaterialAssetPaths.Length; m++)
            {
                mats[m] = AssetDatabase.LoadAssetAtPath<Material>(VatMaterialAssetPaths[m]);
                if (mats[m] == null)
                {
                    allMatsLoaded = false;
                }
            }

            VatUsingMergedAsset = _vatMergedMesh != null
                && _vatMergedMesh.subMeshCount == mats.Length
                && allMatsLoaded;
            SharedVatMaterials = VatUsingMergedAsset ? mats : Array.Empty<Material>();
            SharedVatMaterial = VatUsingMergedAsset
                ? mats[0]
                : PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.48f, 0.66f, 0.80f));
        }

        private bool CheckVatMaterialSharing()
        {
            if (!VatUsingMergedAsset || SharedVatMaterials.Length != VatMaterialAssetPaths.Length)
            {
                return false;
            }

            for (int i = 0; i < _laneVatRenderers.Count; i++)
            {
                if (!RendererMatchesSharedVatMaterials(_laneVatRenderers[i]))
                {
                    return false;
                }
            }
            for (int i = 0; i < VatRenderers.Length; i++)
            {
                if (!RendererMatchesSharedVatMaterials(VatRenderers[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private bool RendererMatchesSharedVatMaterials(Renderer r)
        {
            if (r == null)
            {
                return false;
            }
            Material[] mats = r.sharedMaterials;
            if (mats == null || mats.Length != SharedVatMaterials.Length)
            {
                return false;
            }
            for (int m = 0; m < mats.Length; m++)
            {
                if (!ReferenceEquals(mats[m], SharedVatMaterials[m]))
                {
                    return false;
                }
            }
            return true;
        }

        private void SetupCameraAndLighting()
        {
            GameObject camGo = CreateDontSaveObject("LabCamera", _content);
            LabCamera = camGo.AddComponent<Camera>();
            LabCamera.nearClipPlane = 0.1f;
            LabCamera.farClipPlane = 420f;
            LabCamera.clearFlags = CameraClearFlags.SolidColor;
            LabCamera.backgroundColor = new Color(0.13f, 0.15f, 0.18f);

            GameObject sunGo = CreateDontSaveObject("LabSun", _content);
            Light sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.75f;
            sun.color = new Color(1.0f, 0.96f, 0.90f);
            sun.shadows = LightShadows.Soft;
            sunGo.transform.rotation = Quaternion.Euler(42f, -40f, 0f);

            GameObject fillGo = CreateDontSaveObject("LabFillLight", _content);
            Light fill = fillGo.AddComponent<Light>();
            fill.type = LightType.Directional;
            fill.intensity = 0.50f;
            fill.color = new Color(0.74f, 0.84f, 0.98f);
            fill.shadows = LightShadows.None;
            fillGo.transform.rotation = Quaternion.Euler(26f, 135f, 0f);

            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.38f, 0.42f, 0.48f);
        }

        private void BuildReferenceGrid()
        {
            const int halfX = 124;
            const int halfZ = 66;
            int lineCount = (halfX + 1) + (halfZ + 1);
            var verts = new Vector3[lineCount * 2];
            var indices = new int[lineCount * 2];
            int p = 0;
            for (int x = -halfX; x <= halfX; x += 2)
            {
                verts[p] = new Vector3(x, -0.01f, -halfZ);
                verts[p + 1] = new Vector3(x, -0.01f, halfZ);
                indices[p] = p;
                indices[p + 1] = p + 1;
                p += 2;
            }
            for (int z = -halfZ; z <= halfZ; z += 2)
            {
                verts[p] = new Vector3(-halfX, -0.01f, z);
                verts[p + 1] = new Vector3(halfX, -0.01f, z);
                indices[p] = p;
                indices[p + 1] = p + 1;
                p += 2;
            }

            var mesh = new Mesh { name = "VehicleLabGrid", hideFlags = HideFlags.DontSave };
            mesh.SetVertices(verts, 0, p);
            mesh.SetIndices(indices, 0, p, MeshTopology.Lines, 0);
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject("Grid_2m", _content);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer gridMr = go.AddComponent<MeshRenderer>();
            gridMr.sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Unlit, new Color(0.55f, 0.60f, 0.65f, 0.35f));
            gridMr.shadowCastingMode = ShadowCastingMode.Off;
            gridMr.receiveShadows = false;
        }

        private void BuildCompositeTrackMeshes()
        {
            MicroReliefSurfaceSampler sampler = MicroReliefSurfaceSampler.CreateCompositeLab();
            for (int i = 0; i < TerrainSpecs.Length; i++)
            {
                TerrainSpec spec = TerrainSpecs[i];
                BuildLaneMesh(
                    "Terrain_" + spec.Name,
                    sampler,
                    spec.XMin,
                    spec.XMax,
                    MicroReliefSurfaceSampler.LabZMin,
                    MicroReliefSurfaceSampler.LabZMax,
                    TerrainSegX,
                    TerrainSegZ,
                    spec.Tint,
                    spec.IsStepLane);
            }

            // 南侧 120 台压测平地（58m × 50m，x ∈ [-51, 7], z ∈ [-58, -8]，与北侧大地形留 8m 净空）
            BuildFlatSlab("Stress120_Pad",
                new Vector3(StressPadCenterX, -0.05f, StressPadCenterZ),
                new Vector3(StressPadSizeX, 0.1f, StressPadSizeZ),
                new Color(0.25f, 0.27f, 0.30f));

            // 东南侧 100 台 VAT 展区平地（42m × 44m，x ∈ [18, 60], z ∈ [-54, -10]，与压测区留 11m 净空、与北侧地形留 10m 净空）
            BuildFlatSlab("Vat100_Pad",
                new Vector3(VatPadCenterX, -0.05f, VatPadCenterZ),
                new Vector3(VatPadSizeX, 0.1f, VatPadSizeZ),
                new Color(0.24f, 0.27f, 0.31f));
        }

        private void BuildLaneMesh(
            string name,
            MicroReliefSurfaceSampler sampler,
            float xMin,
            float xMax,
            float zMin,
            float zMax,
            int segX,
            int segZ,
            Color color,
            bool isStepLane)
        {
            int cols = segX + 1;
            int rows = segZ + 1;
            var verts = new Vector3[cols * rows];
            var uvs = new Vector2[cols * rows];
            var norms = new Vector3[cols * rows];
            var tris = new int[segX * segZ * 6];

            for (int r = 0; r < rows; r++)
            {
                float z = Mathf.Lerp(zMin, zMax, (float)r / segZ);
                for (int c = 0; c < cols; c++)
                {
                    float x = Mathf.Lerp(xMin, xMax, (float)c / segX);
                    sampler.SampleSurface(new float2(x, z), out float h, out float3 n);
                    int idx = r * cols + c;
                    verts[idx] = new Vector3(x, h, z);
                    uvs[idx] = new Vector2((float)c / segX, (float)r / segZ);
                    norms[idx] = new Vector3(n.x, n.y, n.z);
                }
            }

            int t = 0;
            for (int r = 0; r < segZ; r++)
            {
                for (int c = 0; c < segX; c++)
                {
                    int a = r * cols + c;
                    int b = a + 1;
                    int d = a + cols;
                    int e = d + 1;
                    tris[t++] = a;
                    tris[t++] = d;
                    tris[t++] = b;
                    tris[t++] = b;
                    tris[t++] = d;
                    tris[t++] = e;
                }
            }

            var mesh = new Mesh { name = name, hideFlags = HideFlags.DontSave };
            mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject(name, _content);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            Material laneMat = CreateMetricTrackMaterial(name + "_Mat", color, isStepLane, xMin, xMax, zMin, zMax);
            MeshRenderer laneMr = go.AddComponent<MeshRenderer>();
            laneMr.sharedMaterial = laneMat;
            laneMr.shadowCastingMode = ShadowCastingMode.Off;
            laneMr.receiveShadows = true;

            // 多级大阶梯按采样器常量自动合并绘制 6 条明黄阶缘警示条（1 Mesh + 1 MR），紧贴曲面避免穿插
            if (isStepLane)
            {
                float[] edgeZs =
                {
                    MicroReliefSurfaceSampler.LabStepRiseZ1,
                    MicroReliefSurfaceSampler.LabStepRiseZ2,
                    MicroReliefSurfaceSampler.LabStepRiseZ3,
                    MicroReliefSurfaceSampler.LabStepFallZ1,
                    MicroReliefSurfaceSampler.LabStepFallZ2,
                    MicroReliefSurfaceSampler.LabStepFallZ3,
                };
                Material stripMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.95f, 0.78f, 0.14f));
                BuildCombinedStepEdgeRibbons(name + "_StepEdgeRibbons", sampler, xMin, xMax, edgeZs, stripMat);
            }
        }

        private Material CreateMetricTrackMaterial(string matName, Color tint, bool isStepLane, float xMin, float xMax, float zMin, float zMax)
        {
            const int size = 512;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true)
            {
                name = matName + "_GridTex",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 8,
                hideFlags = HideFlags.DontSave,
            };
            Color dark = new Color(tint.r * 0.78f, tint.g * 0.78f, tint.b * 0.78f, 1f);
            Color light = new Color(Mathf.Min(1f, tint.r * 1.18f), Mathf.Min(1f, tint.g * 1.18f), Mathf.Min(1f, tint.b * 1.18f), 1f);
            Color line = isStepLane
                ? new Color(0.94f, 0.80f, 0.28f, 1f)
                : new Color(Mathf.Min(1f, tint.r * 1.50f), Mathf.Min(1f, tint.g * 1.50f), Mathf.Min(1f, tint.b * 1.50f), 1f);
            Color stoneLow = new Color(0.68f, 0.62f, 0.52f, 1f);
            Color stoneHigh = new Color(0.82f, 0.76f, 0.66f, 1f);
            Color ditchLow = new Color(0.20f, 0.16f, 0.12f, 1f);
            Color ditchHigh = new Color(0.09f, 0.07f, 0.05f, 1f);

            var pixels = new Color[size * size];
            for (int py = 0; py < size; py++)
            {
                float wz = Mathf.Lerp(zMin, zMax, (py + 0.5f) / size);
                float lz = wz - zMin;
                float modZ = Mathf.Repeat(lz, 2f);
                int cellZ = Mathf.FloorToInt(lz);
                bool lineZ = modZ < 0.05f;

                int rowOffset = py * size;
                for (int px = 0; px < size; px++)
                {
                    float wx = Mathf.Lerp(xMin, xMax, (px + 0.5f) / size);
                    float lx = wx - xMin;
                    float modX = Mathf.Repeat(lx, 2f);
                    bool majorLine = modX < 0.05f || lineZ;
                    bool checker = (Mathf.FloorToInt(lx) + cellZ) % 2 == 0;
                    Color baseCol = majorLine ? line : (checker ? light : dark);

                    float micro = MicroReliefSurfaceSampler.SampleCompositeLabMicroFeature(new float2(wx, wz));
                    if (micro > 0.005f)
                    {
                        float u = Mathf.Clamp01((micro - 0.010f) / (0.075f - 0.010f));
                        float w = u * u * (3f - 2f * u);
                        Color stoneCol = Color.Lerp(stoneLow, stoneHigh, Mathf.Clamp01(micro / 0.160f));
                        baseCol = Color.Lerp(baseCol, stoneCol, w);
                    }
                    else if (micro < -0.005f)
                    {
                        float u = Mathf.Clamp01((-micro - 0.010f) / (0.075f - 0.010f));
                        float w = u * u * (3f - 2f * u);
                        Color ditchCol = Color.Lerp(ditchLow, ditchHigh, Mathf.Clamp01(-micro / 0.160f));
                        baseCol = Color.Lerp(baseCol, ditchCol, w);
                    }

                    pixels[rowOffset + px] = baseCol;
                }
            }
            tex.SetPixels(pixels);
            tex.Apply(true, true);
            _ownedAssets.Add(tex);

            var mat = new Material(PresentationMaterials.FindShader(PresentationMaterialUse.Lit))
            {
                name = matName,
                color = Color.white,
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
            };
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.16f);
            _ownedAssets.Add(mat);
            return mat;
        }

        private void BuildCombinedStepEdgeRibbons(string stripName, MicroReliefSurfaceSampler sampler, float xMin, float xMax, float[] centerZs, Material mat)
        {
            const int segX = 12;
            const int segZ = 4;
            const float halfDepth = 0.14f;
            const float liftY = 0.015f;

            int stripCount = centerZs.Length;
            int cols = segX + 1;
            int rows = segZ + 1;
            int vertsPerStrip = cols * rows;
            int trisPerStrip = segX * segZ * 6;
            var verts = new Vector3[stripCount * vertsPerStrip];
            var norms = new Vector3[stripCount * vertsPerStrip];
            var tris = new int[stripCount * trisPerStrip];

            int t = 0;
            for (int s = 0; s < stripCount; s++)
            {
                float centerZ = centerZs[s];
                int vBase = s * vertsPerStrip;
                for (int r = 0; r < rows; r++)
                {
                    float z = Mathf.Lerp(centerZ - halfDepth, centerZ + halfDepth, (float)r / segZ);
                    for (int c = 0; c < cols; c++)
                    {
                        float x = Mathf.Lerp(xMin, xMax, (float)c / segX);
                        sampler.SampleSurface(new float2(x, z), out float h, out float3 n);
                        int idx = vBase + r * cols + c;
                        verts[idx] = new Vector3(x, h + liftY, z);
                        norms[idx] = new Vector3(n.x, n.y, n.z);
                    }
                }

                for (int r = 0; r < segZ; r++)
                {
                    for (int c = 0; c < segX; c++)
                    {
                        int a = vBase + r * cols + c;
                        int b = a + 1;
                        int d = a + cols;
                        int e = d + 1;
                        tris[t++] = a;
                        tris[t++] = d;
                        tris[t++] = b;
                        tris[t++] = b;
                        tris[t++] = d;
                        tris[t++] = e;
                    }
                }
            }

            var mesh = new Mesh { name = stripName + "_Mesh", hideFlags = HideFlags.DontSave };
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject(stripName, _content);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = true;
        }

        private void BuildFlatSlab(string name, Vector3 pos, Vector3 scale, Color color)
        {
            var mesh = new Mesh { name = name + "_Mesh", hideFlags = HideFlags.DontSave };
            float hx = scale.x * 0.5f;
            float hz = scale.z * 0.5f;
            mesh.vertices = new[]
            {
                new Vector3(-hx, 0f, -hz),
                new Vector3(hx, 0f, -hz),
                new Vector3(-hx, 0f, hz),
                new Vector3(hx, 0f, hz),
            };
            mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
            mesh.triangles = new[] { 0, 2, 1, 1, 2, 3 };
            mesh.RecalculateBounds();
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject(name, _content);
            go.transform.localPosition = new Vector3(pos.x, pos.y + scale.y * 0.5f, pos.z);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, color);
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = true;
        }

        private void BuildLaneDemoVehicles()
        {
            Transform group = CreateDontSaveObject("TrackDemos", _content).transform;
            GameObject weaponPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(DemoWeaponPrefabPath);
            var chassisPrefabs = new GameObject[ChassisSpecs.Length];
            for (int c = 0; c < ChassisSpecs.Length; c++)
            {
                chassisPrefabs[c] = AssetDatabase.LoadAssetAtPath<GameObject>(ChassisSpecs[c].PrefabPath);
            }

            bool allFormal = true;
            bool allLeggedIk = true;
            int seq = 0;
            for (int t = 0; t < TerrainSpecs.Length; t++)
            {
                TerrainSpec terrain = TerrainSpecs[t];
                for (int c = 0; c < ChassisSpecs.Length; c++)
                {
                    ChassisSpec chassis = ChassisSpecs[c];
                    string demoName = $"Demo_{terrain.Name}_{chassis.Label}";
                    float laneX = terrain.CenterX + chassis.LaneOffsetX;
                    DemoVehicle v;

                    if (chassis.IsLeggedVat)
                    {
                        v = CreateLeggedVatDemoVehicle(group, demoName, LaneDemoKeyBase + seq, t, terrain.Name, c, chassis, chassisPrefabs[c]);
                        if (!v.UsingIk)
                        {
                            allLeggedIk = false;
                            if (v.VatRenderer != null)
                            {
                                _laneVatRenderers.Add(v.VatRenderer);
                            }
                        }
                    }
                    else
                    {
                        GameObject prefab = chassisPrefabs[c];
                        v = CreateFormalVehicle(group, demoName, LaneDemoKeyBase + seq, chassis.Archetype, prefab, chassis.MountWeapon ? weaponPrefab : null, chassis.IsHover, chassis.GroundOffsetY, strictHullOnlyShadows: false);
                        v.TerrainIndex = t;
                        v.TerrainName = terrain.Name;
                        v.ChassisIndex = c;
                        v.ChassisId = chassis.Id;
                        v.Name = demoName;
                        v.UsingFormalAsset = prefab != null;
                        v.UsingSharedVatMaterials = true;
                        v.GroundOffsetY = chassis.GroundOffsetY;
                        v.HalfLength = chassis.HalfLength;
                        v.HalfWidth = chassis.HalfWidth;
                    }

                    if (!v.UsingFormalAsset)
                    {
                        allFormal = false;
                    }

                    float speedMul = 0.94f + (t % 3) * 0.06f;
                    v.LaneX = laneX;
                    v.ZMin = LaneDriveZMin;
                    v.ZMax = LaneDriveZMax;
                    v.Speed = chassis.BaseSpeed * speedMul;
                    v.Phase = DemoPhaseTable[t, c];
                    v.VatPhase = (0.25f + seq * 0.137f) % 1f;

                    float range = v.ZMax - v.ZMin;
                    float initZ = v.ZMin + EvalSoftPingPong(v.Phase * range, range);
                    v.PrevZ = initZ;
                    v.CurrentSignedSpeed = 0f;
                    v.Root.localPosition = new Vector3(laneX, 0f, initZ);

                    VehicleGroundSystem.Register(v.Key, this, chassis.HalfLength, chassis.HalfWidth, chassis.Archetype, v.BodyPivot, v.Root);
                    GetChassisCompliance(chassis.Label, out float jounce, out float droop, out float bellyClearance);
                    VehicleGroundSystem.SetChassisCompliance(v.Key, jounce, droop, bellyClearance);

                    var deformRig = new ChassisDeformationRig();
                    // 方案 1：实时真锁脚 IK 六足由 LeggedIkGaitSystem 驱动 18 关节贴合地形，不再叠加 VAT 四角 Y 偏移
                    ChassisDeformKind deformKind = v.UsingIk ? ChassisDeformKind.None : ResolveChassisDeformKind(chassis);
                    deformRig.Bind(
                        v.ModelNode,
                        deformKind,
                        createWheeledAxleLinks: true,
                        leggedVatRenderer: (!v.UsingIk && chassis.IsLeggedVat) ? v.VatRenderer : null,
                        halfLength: chassis.HalfLength,
                        halfWidth: chassis.HalfWidth);
                    v.DeformRig = deformRig;

                    _laneDemos.Add(v);
                    _demoSummary.Add(new DemoChassisInfo
                    {
                        Key = v.Key,
                        Name = v.Name,
                        TerrainName = v.TerrainName,
                        TerrainIndex = v.TerrainIndex,
                        ChassisId = v.ChassisId,
                        ChassisIndex = v.ChassisIndex,
                        UsingFormalAsset = v.UsingFormalAsset,
                        UsingSharedVatMaterials = v.UsingSharedVatMaterials,
                        UsingIk = v.UsingIk,
                        GroundOffsetY = v.GroundOffsetY,
                        HalfLength = v.HalfLength,
                        HalfWidth = v.HalfWidth,
                        WorldX = laneX,
                        WorldZ = initZ,
                    });
                    seq++;
                }
            }

            LaneLeggedUsingIk = allLeggedIk;
            LaneDemosUsingFormalAssets = allFormal && _laneDemos.Count == DemoVehicleTargetCount;
        }

        private DemoVehicle CreateLeggedVatDemoVehicle(
            Transform parent,
            string name,
            int key,
            int terrainIndex,
            string terrainName,
            int chassisIndex,
            ChassisSpec spec,
            GameObject fallbackPrefab)
        {
            GameObject root = CreateDontSaveObject(name, parent);
            GameObject bodyPivot = CreateDontSaveObject("BodyPivot", root.transform);
            Transform modelNode = bodyPivot.transform;
            Renderer vatRenderer = null;
            bool usingFormal = false;
            bool usingSharedVat = false;
            bool usingIk = false;

            if (fallbackPrefab != null)
            {
                GameObject instance = Instantiate(fallbackPrefab, bodyPivot.transform, false);
                instance.name = fallbackPrefab.name;
                instance.transform.localPosition = new Vector3(0f, spec.GroundOffsetY, 0f);
                instance.transform.localRotation = ModelForwardToPlusZ;
                instance.transform.localScale = Vector3.one;
                StripCollidersAndMarkDontSave(instance);
                modelNode = instance.transform;
                usingFormal = true;

                // 方案 1：北侧 4 条大起伏跑道六足默认走原生 18 关节世界空间锁脚 2-Link IK（零材质克隆）
                if (LeggedIkGaitSystem.HasValidHexapodRig(instance.transform)
                    && LeggedIkGaitSystem.Register(key, root.transform, instance.transform, this))
                {
                    usingIk = true;
                    usingSharedVat = false;
                    ApplyShadowPolicy(instance, strictHullOnly: false, isLeggedIk: true);
                }
                else if (VatUsingMergedAsset && _vatMergedMesh != null)
                {
                    Kill(instance);
                    GameObject vatGo = CreateDontSaveObject("mch_player_legged_vat", bodyPivot.transform);
                    vatGo.transform.localPosition = new Vector3(0f, spec.GroundOffsetY, 0f);
                    vatGo.transform.localRotation = ModelForwardToPlusZ;
                    vatGo.transform.localScale = Vector3.one;
                    vatGo.AddComponent<MeshFilter>().sharedMesh = _vatMergedMesh;
                    MeshRenderer mr = vatGo.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = SharedVatMaterials;
                    mr.shadowCastingMode = ShadowCastingMode.On;
                    mr.receiveShadows = true;
                    vatRenderer = mr;
                    modelNode = vatGo.transform;
                    usingSharedVat = RendererMatchesSharedVatMaterials(mr);
                }
                else
                {
                    ApplyShadowPolicy(instance, strictHullOnly: false, isLeggedIk: true);
                }
            }
            else if (VatUsingMergedAsset && _vatMergedMesh != null)
            {
                GameObject vatGo = CreateDontSaveObject("mch_player_legged_vat", bodyPivot.transform);
                vatGo.transform.localPosition = new Vector3(0f, spec.GroundOffsetY, 0f);
                vatGo.transform.localRotation = ModelForwardToPlusZ;
                vatGo.transform.localScale = Vector3.one;
                vatGo.AddComponent<MeshFilter>().sharedMesh = _vatMergedMesh;
                MeshRenderer mr = vatGo.AddComponent<MeshRenderer>();
                // 严格使用 sharedMaterials 共享 4 份 PBR VAT 材质，严禁克隆
                mr.sharedMaterials = SharedVatMaterials;
                mr.shadowCastingMode = ShadowCastingMode.On;
                mr.receiveShadows = true;
                vatRenderer = mr;
                modelNode = vatGo.transform;
                usingFormal = true;
                usingSharedVat = RendererMatchesSharedVatMaterials(mr);
            }

            return new DemoVehicle
            {
                Key = key,
                Name = name,
                TerrainName = terrainName,
                TerrainIndex = terrainIndex,
                ChassisId = spec.Id,
                ChassisIndex = chassisIndex,
                UsingFormalAsset = usingFormal,
                UsingSharedVatMaterials = usingSharedVat,
                UsingIk = usingIk,
                GroundOffsetY = spec.GroundOffsetY,
                HalfLength = spec.HalfLength,
                HalfWidth = spec.HalfWidth,
                Root = root.transform,
                BodyPivot = bodyPivot.transform,
                ModelNode = modelNode,
                VatRenderer = vatRenderer,
                Wheels = Array.Empty<WheelPart>(),
                Belts = Array.Empty<BeltPart>(),
                Spinners = Array.Empty<SpinnerPart>(),
                Thrusters = Array.Empty<Transform>(),
                ThrusterBaseRots = Array.Empty<Quaternion>(),
                Archetype = spec.Archetype,
                IsHover = false,
                IsLeggedVat = true,
            };
        }

        private void BuildStress120Zone()
        {
            Transform group = CreateDontSaveObject("Stress120Zone", _content).transform;
            GameObject[] formalPrefabs =
            {
                AssetDatabase.LoadAssetAtPath<GameObject>(WheeledPrefabPath),
                AssetDatabase.LoadAssetAtPath<GameObject>(TrackedPrefabPath),
                AssetDatabase.LoadAssetAtPath<GameObject>(HoverPrefabPath),
                AssetDatabase.LoadAssetAtPath<GameObject>(BurrowPrefabPath),
            };
            VehicleArchetype[] archetypes =
            {
                VehicleArchetype.Wheel,
                VehicleArchetype.Track,
                VehicleArchetype.Hover,
                VehicleArchetype.Track,
            };

            bool allFormal = true;
            for (int p = 0; p < formalPrefabs.Length; p++)
            {
                if (formalPrefabs[p] == null)
                {
                    allFormal = false;
                }
            }

            const int cols = 12;
            const int rows = 10;
            const float pitchX = 4.4f;
            const float pitchZ = 4.6f;
            float startX = StressPadCenterX - (cols - 1) * 0.5f * pitchX;
            float startZ = StressPadCenterZ - (rows - 1) * 0.5f * pitchZ;

            int idx = 0;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (idx >= StressUnitTargetCount)
                    {
                        break;
                    }
                    int slot = idx % formalPrefabs.Length;
                    VehicleArchetype arch = archetypes[slot];
                    GameObject prefab = formalPrefabs[slot];
                    bool isHover = slot == 2;

                    DemoVehicle v = CreateFormalVehicle(group, $"Stress_{idx:D3}", StressKeyBase + idx, arch, prefab, null, isHover, 0f, strictHullOnlyShadows: true);
                    float x = startX + c * pitchX;
                    float z = startZ + r * pitchZ;
                    v.LaneX = x;
                    v.ZMin = z;
                    v.ZMax = z;
                    v.PrevZ = z;
                    v.Root.localPosition = new Vector3(x, 0f, z);
                    VehicleGroundSystem.Register(v.Key, this, 0.7f, 0.5f, arch, v.BodyPivot, v.Root);
                    _stressVehicles.Add(v);
                    idx++;
                }
            }
            StressUnitCount = _stressVehicles.Count;
            StressZoneUsingFormalAssets = allFormal && StressUnitCount == StressUnitTargetCount;
        }

        private void BuildVat100Showcase()
        {
            Transform group = CreateDontSaveObject("Vat100Legion", _content).transform;

            // 前排左侧并排放置 1 台原版 19 部件静态正式六足 Prefab，方便零距离对比 4 材质 PBR VAT 贴图一致性
            const float pitch = 3.6f;
            const int cols = 10;
            const int rows = 10;
            float vatStartX = VatPadCenterX - 14.4f; // 24.6f..57.0f，左侧 21.0f 放静态对照机，两侧均留 1.36m 边距
            float vatStartZ = VatPadCenterZ - (rows - 1) * 0.5f * pitch; // -48.2f..-15.8f，南北均留 5.8m 边距

            GameObject leggedRefPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(LeggedPrefabPath);
            if (leggedRefPrefab != null)
            {
                GameObject refGo = Instantiate(leggedRefPrefab, group, false);
                refGo.name = "LeggedStaticReference_Compare";
                refGo.transform.localPosition = new Vector3(vatStartX - pitch, 0f, vatStartZ);
                refGo.transform.localRotation = ModelForwardToPlusZ;
                refGo.transform.localScale = Vector3.one;
                StripCollidersAndMarkDontSave(refGo);
                ApplyShadowPolicy(refGo, strictHullOnly: false, isLeggedIk: true);
            }

            var renderers = new Renderer[VatUnitTargetCount];
            _vatPhases = new float[VatUnitTargetCount];
            ResetVatGlobalPhaseOffset();

            for (int i = 0; i < VatUnitTargetCount; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float x = vatStartX + c * pitch;
                float z = vatStartZ + r * pitch;

                GameObject go;
                if (VatUsingMergedAsset && _vatMergedMesh != null)
                {
                    go = CreateDontSaveObject($"LeggedVat_{i:D3}", group);
                    go.AddComponent<MeshFilter>().sharedMesh = _vatMergedMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = SharedVatMaterials;
                    mr.shadowCastingMode = ShadowCastingMode.On;
                    mr.receiveShadows = true;
                    renderers[i] = mr;
                }
                else if (leggedRefPrefab != null)
                {
                    go = Instantiate(leggedRefPrefab, group, false);
                    go.name = $"LeggedStaticFallback_{i:D3}";
                    StripCollidersAndMarkDontSave(go);
                    ApplyShadowPolicy(go, strictHullOnly: false, isLeggedIk: true);
                    renderers[i] = go.GetComponentInChildren<MeshRenderer>();
                }
                else
                {
                    go = CreateDontSaveObject($"LeggedMissing_{i:D3}", group);
                    renderers[i] = null;
                }

                go.transform.localPosition = new Vector3(x, 0f, z);
                go.transform.localRotation = ModelForwardToPlusZ;
                // 0.25 起始相位让最前排 0 号对照机处于三足高抬 (+0.184m) 迈步帧，直观展示真实步态与贴图一致性
                _vatPhases[i] = (0.25f + i * 0.137f) % 1f;
            }

            VatRenderers = renderers;
            VatUnitCount = renderers.Length;
        }

        private DemoVehicle CreateFormalVehicle(
            Transform parent,
            string name,
            int key,
            VehicleArchetype arch,
            GameObject chassisPrefab,
            GameObject weaponPrefab,
            bool isHover,
            float groundOffsetY,
            bool strictHullOnlyShadows)
        {
            GameObject root = CreateDontSaveObject(name, parent);
            GameObject bodyPivot = CreateDontSaveObject("BodyPivot", root.transform);
            Transform modelNode = bodyPivot.transform;

            var wheels = new List<WheelPart>(16);
            var belts = new List<BeltPart>(4);
            var spinners = new List<SpinnerPart>(4);
            var thrusters = new List<Transform>(4);

            if (chassisPrefab != null)
            {
                GameObject instance = Instantiate(chassisPrefab, bodyPivot.transform, false);
                instance.name = chassisPrefab.name;
                instance.transform.localPosition = new Vector3(0f, isHover ? groundOffsetY + HoverBaseClearanceY : groundOffsetY, 0f);
                instance.transform.localRotation = ModelForwardToPlusZ;
                instance.transform.localScale = Vector3.one;
                StripCollidersAndMarkDontSave(instance);
                modelNode = instance.transform;

                if (weaponPrefab != null)
                {
                    Transform weaponSocket = FindDeep(instance.transform, "skt_weapon");
                    if (weaponSocket != null)
                    {
                        GameObject weaponGo = Instantiate(weaponPrefab, weaponSocket, false);
                        weaponGo.name = weaponPrefab.name;
                        weaponGo.transform.localPosition = Vector3.zero;
                        weaponGo.transform.localRotation = Quaternion.identity;
                        weaponGo.transform.localScale = Vector3.one;
                        StripCollidersAndMarkDontSave(weaponGo);
                    }
                }

                ApplyShadowPolicy(instance, strictHullOnlyShadows, isLeggedIk: false);

                _mpb ??= new MaterialPropertyBlock();
                Transform[] all = instance.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if (t == null || t == instance.transform)
                    {
                        continue;
                    }
                    string lower = t.name.ToLowerInvariant();
                    if (lower.StartsWith("skt_", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Renderer r = t.GetComponent<Renderer>();
                    if (r != null && (lower.Contains("p_track_belt") || (!lower.Contains("shell") && HasTrackScrollProp(r))))
                    {
                        float tileLen = ResolveTrackTileLength(r);
                        belts.Add(new BeltPart { Renderer = r, TileLength = tileLen, Scroll = 0f });
                        r.GetPropertyBlock(_mpb);
                        _mpb.SetFloat(PresentationMaterials.TrackScrollPropId, 0f);
                        r.SetPropertyBlock(_mpb);
                        continue;
                    }

                    if (!lower.Contains("fender") && !lower.Contains("frame") && !lower.Contains("belt") && !lower.Contains("bogie")
                        && (lower.Contains("sprocket") || lower.Contains("idler") || lower.Contains("wheel") || lower.Contains("roller")))
                    {
                        bool isTrackWheel = arch == VehicleArchetype.Track
                                            || lower.Contains("sprocket")
                                            || lower.Contains("idler")
                                            || lower.Contains("roller");
                        bool isFront = !isTrackWheel && (lower.Contains("_fl") || lower.Contains("_fr") || lower.Contains("front"));
                        float radius = ResolveWheelRadius(t, isTrackWheel ? 0.16f : WheelRadius);
                        wheels.Add(new WheelPart
                        {
                            Node = t,
                            BaseRot = t.localRotation,
                            Radius = radius,
                            RollDeg = 0f,
                            IsFront = isFront,
                            IsTrackWheel = isTrackWheel,
                        });
                    }
                    else if (lower.Contains("j_drill") || lower.Contains("j_cutter") || lower.Contains("rotary_cutter"))
                    {
                        spinners.Add(new SpinnerPart { Node = t, BaseRot = t.localRotation });
                    }
                    else if (lower.Contains("j_thruster"))
                    {
                        thrusters.Add(t);
                    }
                }
            }

            var thrusterBaseRots = new Quaternion[thrusters.Count];
            for (int i = 0; i < thrusters.Count; i++)
            {
                thrusterBaseRots[i] = thrusters[i].localRotation;
            }

            return new DemoVehicle
            {
                Key = key,
                Root = root.transform,
                BodyPivot = bodyPivot.transform,
                ModelNode = modelNode,
                Wheels = wheels.ToArray(),
                Belts = belts.ToArray(),
                Spinners = spinners.ToArray(),
                Thrusters = thrusters.ToArray(),
                ThrusterBaseRots = thrusterBaseRots,
                Archetype = arch,
                IsHover = isHover,
                GroundOffsetY = groundOffsetY,
            };
        }

        private static void GetChassisCompliance(string label, out float jounce, out float droop, out float bellyClearance)
        {
            switch (label)
            {
                case "Wheeled":
                    jounce = 0.155f; droop = 0.160f; bellyClearance = 0.110f;
                    break;
                case "Burrow":
                    jounce = 0.068f; droop = 0.080f; bellyClearance = 0.065f;
                    break;
                case "Colossus":
                    jounce = 0.095f; droop = 0.095f; bellyClearance = 0.075f;
                    break;
                case "Hover":
                    jounce = 0.140f; droop = 0.110f; bellyClearance = 0.100f;
                    break;
                case "Legged":
                    jounce = 0.150f; droop = 0.150f; bellyClearance = 0.140f;
                    break;
                default: // Tracked
                    jounce = 0.085f; droop = 0.085f; bellyClearance = 0.070f;
                    break;
            }
        }

        private static ChassisDeformKind ResolveChassisDeformKind(ChassisSpec spec)
        {
            if (spec.IsLeggedVat) return ChassisDeformKind.LeggedVat;
            if (spec.IsHover) return ChassisDeformKind.Hover;
            if (spec.Archetype == VehicleArchetype.Wheel) return ChassisDeformKind.Wheeled;
            return ChassisDeformKind.Tracked;
        }

        private void UpdateLaneDemos(float gameDt)
        {
            _mpb ??= new MaterialPropertyBlock();
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                DemoVehicle v = _laneDemos[i];
                float z;
                float signedSpeed;
                if (v.HasPositionOverride)
                {
                    z = v.OverrideZ;
                    signedSpeed = 0f;
                }
                else
                {
                    float range = Mathf.Max(0.1f, v.ZMax - v.ZMin);
                    float zOffset = EvalSoftPingPong((float)_simSeconds * v.Speed + v.Phase * range, range, out float exactSpeedFactor);
                    z = v.ZMin + zOffset;
                    signedSpeed = gameDt > 1e-5f ? (z - v.PrevZ) / gameDt : v.Speed * exactSpeedFactor;
                }
                v.PrevZ = z;
                if (Paused || v.HasPositionOverride)
                {
                    v.CurrentSignedSpeed = 0f;
                }
                else if (gameDt > 1e-5f)
                {
                    float alpha = 1f - Mathf.Exp(-gameDt * 18f);
                    v.CurrentSignedSpeed += (signedSpeed - v.CurrentSignedSpeed) * alpha;
                }
                v.Root.localPosition = new Vector3(v.LaneX, 0f, z);

                if (v.IsLeggedVat)
                {
                    if (!v.UsingIk && v.VatRenderer != null && VatUsingMergedAsset)
                    {
                        v.VatPhase = LeggedVatPhaseMath.AdvancePhaseBySpeed(v.VatPhase, v.CurrentSignedSpeed, gameDt);
                        LeggedVatPhaseMath.ApplyDrivenPhaseToRenderer(v.VatRenderer, _mpb, v.VatPhase);
                    }
                    continue;
                }

                DriveVehicleParts(v, gameDt, signedSpeed, v.HasPositionOverride ? 0f : Mathf.Sin((float)_simSeconds * 1.4f + i) * MaxSteerDeg * 0.45f, i);
            }
        }

        private bool ShouldUpdateStressVehicles()
        {
            if (LabCamera == null || CameraPreset == LabCameraPreset.Stress120)
            {
                return true;
            }

            if (StressPadBounds.SqrDistance(LabCamera.transform.position) >= StressWakeDistanceSq)
            {
                return false;
            }

            GeometryUtility.CalculateFrustumPlanes(LabCamera, _frustumPlanes);
            return GeometryUtility.TestPlanesAABB(_frustumPlanes, StressPadBounds);
        }

        private void UpdateStressVehicles(float gameDt)
        {
            if (gameDt <= 0f || _stressVehicles.Count == 0)
            {
                return;
            }

            if (!ShouldUpdateStressVehicles())
            {
                _stressWasSleeping = true;
                return;
            }

            bool wokeFromSleep = _stressWasSleeping;
            _stressWasSleeping = false;
            float simT = (float)_simSeconds * 0.8f;

            for (int i = 0; i < _stressVehicles.Count; i++)
            {
                DemoVehicle v = _stressVehicles[i];
                float z = v.ZMin + Mathf.Sin(simT + i * 0.23f) * 0.2f;
                float signedSpeed = wokeFromSleep ? 0f : (z - v.PrevZ) / gameDt;
                v.PrevZ = z;
                v.Root.localPosition = new Vector3(v.LaneX, 0f, z);
                DriveVehicleParts(v, gameDt, signedSpeed, 0f, i);
            }
        }

        private void DriveVehicleParts(DemoVehicle v, float gameDt, float signedSpeed, float steerDeg, int index)
        {
            bool hasMotion = Mathf.Abs(signedSpeed) > 1e-6f;
            if (gameDt > 0f && hasMotion && v.Belts != null && v.Belts.Length > 0)
            {
                _mpb ??= new MaterialPropertyBlock();
                for (int b = 0; b < v.Belts.Length; b++)
                {
                    BeltPart bp = v.Belts[b];
                    if (bp.Renderer == null)
                    {
                        continue;
                    }
                    bp.Scroll = Mathf.Repeat(bp.Scroll + (signedSpeed * gameDt) / bp.TileLength, 1f);
                    v.Belts[b] = bp;
                    bp.Renderer.GetPropertyBlock(_mpb);
                    _mpb.SetFloat(PresentationMaterials.TrackScrollPropId, bp.Scroll);
                    bp.Renderer.SetPropertyBlock(_mpb);
                }
            }

            bool hasSteer = Mathf.Abs(steerDeg) > 1e-4f;
            if (gameDt > 0f && (hasMotion || hasSteer) && v.Wheels != null && v.Wheels.Length > 0)
            {
                // 正式 Prefab 遵循 +X 车头、+Z 左轴：前进对应绕 +Z 负角滚动
                Quaternion steerRot = hasSteer
                    ? Quaternion.AngleAxis(Mathf.Clamp(steerDeg, -MaxSteerDeg, MaxSteerDeg), Vector3.up)
                    : Quaternion.identity;

                for (int w = 0; w < v.Wheels.Length; w++)
                {
                    WheelPart wp = v.Wheels[w];
                    if (wp.Node == null)
                    {
                        continue;
                    }
                    if (hasMotion)
                    {
                        float wheelDelta = (signedSpeed * gameDt / wp.Radius) * Mathf.Rad2Deg;
                        wp.RollDeg = Mathf.Repeat(wp.RollDeg - wheelDelta, 360f);
                        v.Wheels[w] = wp;
                    }
                    Quaternion spin = Quaternion.AngleAxis(wp.RollDeg, Vector3.forward);
                    wp.Node.localRotation = (hasSteer && wp.IsFront && !wp.IsTrackWheel ? steerRot * spin : spin) * wp.BaseRot;
                }
            }

            if (gameDt > 0f && v.Spinners.Length > 0)
            {
                float spinRate = 180f + Mathf.Abs(signedSpeed) * 200f;
                v.SpinAngleDeg = Mathf.Repeat(v.SpinAngleDeg + spinRate * gameDt, 360f);
                Quaternion rot = Quaternion.AngleAxis(v.SpinAngleDeg, Vector3.right);
                for (int s = 0; s < v.Spinners.Length; s++)
                {
                    if (v.Spinners[s].Node != null)
                    {
                        v.Spinners[s].Node.localRotation = rot * v.Spinners[s].BaseRot;
                    }
                }
            }

            if (v.IsHover && v.ModelNode != null && v.ModelNode != v.BodyPivot)
            {
                float bob = HoverBaseClearanceY + Mathf.Sin((float)_simSeconds * 3.8f + index * 0.7f) * HoverBobAmplitudeY;
                v.ModelNode.localPosition = new Vector3(0f, v.GroundOffsetY + bob, 0f);
                for (int t = 0; t < v.Thrusters.Length; t++)
                {
                    if (v.Thrusters[t] != null)
                    {
                        float tilt = Mathf.Clamp(signedSpeed * 3.5f, -14f, 14f);
                        v.Thrusters[t].localRotation = Quaternion.AngleAxis(tilt, Vector3.forward) * v.ThrusterBaseRots[t];
                    }
                }
            }
        }

        private void RefreshDemoTelemetry()
        {
            float maxPitch = 0f;
            float maxRoll = 0f;
            float minClearance = _laneDemos.Count > 0 ? float.MaxValue : 0f;
            float maxWheelComp = 0f;
            float maxWheelExt = 0f;
            float maxAxleAngle = 0f;
            float maxBeltDeform = 0f;

            for (int i = 0; i < _laneDemos.Count; i++)
            {
                DemoVehicle v = _laneDemos[i];
                VehicleGroundSystem.TryGetGroundPose(v.Key, out VehicleGroundPose pose);
                float absP = Mathf.Abs(pose.GroundPitchDeg);
                float absR = Mathf.Abs(pose.GroundRollDeg);
                if (absP > maxPitch) maxPitch = absP;
                if (absR > maxRoll) maxRoll = absR;
                if (pose.UnderbodyClearance < minClearance) minClearance = pose.UnderbodyClearance;

                ChassisDeformTelemetry tel = v.DeformRig != null ? v.DeformRig.Telemetry : default;
                if (tel.Kind == ChassisDeformKind.Wheeled)
                {
                    if (tel.MaxCompressionMeters > maxWheelComp) maxWheelComp = tel.MaxCompressionMeters;
                    if (tel.MaxExtensionMeters > maxWheelExt) maxWheelExt = tel.MaxExtensionMeters;
                    if (tel.MaxAxleAngleDeg > maxAxleAngle) maxAxleAngle = tel.MaxAxleAngleDeg;
                }
                else if (tel.Kind == ChassisDeformKind.Tracked)
                {
                    if (tel.MaxTrackBeltDeformMeters > maxBeltDeform) maxBeltDeform = tel.MaxTrackBeltDeformMeters;
                }

                Vector3 worldPos = v.Root != null ? v.Root.localPosition : new Vector3(v.LaneX, 0f, v.PrevZ);
                if (i < _demoSummary.Count)
                {
                    DemoChassisInfo info = _demoSummary[i];
                    info.WorldX = worldPos.x;
                    info.WorldZ = worldPos.z;
                    info.GroundY = pose.GroundY;
                    info.GroundPitchDeg = pose.GroundPitchDeg;
                    info.GroundRollDeg = pose.GroundRollDeg;
                    info.UnderbodyClearance = pose.UnderbodyClearance;
                    info.MaxCompression = tel.MaxCompressionMeters;
                    info.MaxExtension = tel.MaxExtensionMeters;
                    info.MaxAxleAngleDeg = tel.MaxAxleAngleDeg;
                    info.MaxTrackBeltDeform = tel.MaxTrackBeltDeformMeters;
                    _demoSummary[i] = info;
                }
            }

            MaxDemoAbsPitchDeg = maxPitch;
            MaxDemoAbsRollDeg = maxRoll;
            MinDemoUnderbodyClearance = _laneDemos.Count > 0 ? minClearance : 0f;
            MaxDemoWheelCompression = maxWheelComp;
            MaxDemoWheelExtension = maxWheelExt;
            MaxDemoAxleAngleDeg = maxAxleAngle;
            MaxDemoTrackBeltDeform = maxBeltDeform;
        }

        private void ResetVatGlobalPhaseOffset()
        {
            _vatGlobalPhase = 0f;
            Shader.SetGlobalFloat(VatGlobalPhaseOffsetPropId, 0f);
        }

        private void InitializeVat100PropertyBlocks()
        {
            ResetVatGlobalPhaseOffset();
            if (VatRenderers == null || VatRenderers.Length == 0 || !VatUsingMergedAsset)
            {
                return;
            }

            _mpb ??= new MaterialPropertyBlock();
            for (int i = 0; i < VatRenderers.Length; i++)
            {
                Renderer mr = VatRenderers[i];
                if (mr == null)
                {
                    continue;
                }

                // 每台仅初始化写 1 次静态错峰相位与全局锁相哨兵 (-100f)，严禁调用 Clear()
                mr.GetPropertyBlock(_mpb);
                _mpb.SetFloat(VatPhasePropId, LeggedVatPhaseMath.WrapPhase01(_vatPhases[i]));
                _mpb.SetFloat(VatSpeedPropId, VatGlobalPhaseLockSentinel);
                mr.SetPropertyBlock(_mpb);
            }
        }

        private void UpdateVat100Showcase(float gameDt)
        {
            if (gameDt <= 0f || VatRenderers == null || VatRenderers.Length == 0 || !VatUsingMergedAsset)
            {
                return;
            }

            // 仅推进全局标量相位并写入 1 次全局 Shader uniform（0 次/帧 SetPropertyBlock），
            // 与逐台 AdvancePhaseBySpeed 数学等价：暂停即定帧零跳变、慢放等比、零 _Time.y 依赖。
            _vatGlobalPhase = LeggedVatPhaseMath.AdvancePhaseBySpeed(_vatGlobalPhase, VatShowcaseWalkSpeed, gameDt);
            Shader.SetGlobalFloat(VatGlobalPhaseOffsetPropId, _vatGlobalPhase);
        }

        private static void ApplyShadowPolicy(GameObject root, bool strictHullOnly, bool isLeggedIk)
        {
            if (root == null)
            {
                return;
            }

            MeshRenderer[] renderers = root.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null)
                {
                    continue;
                }

                string nodeName = mr.gameObject.name;
                bool cast;
                if (strictHullOnly)
                {
                    cast = string.Equals(nodeName, "p_hull", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    cast = string.Equals(nodeName, "p_hull", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(nodeName, "p_cannon_barrel", StringComparison.OrdinalIgnoreCase)
                        || nodeName.StartsWith("p_track_shell", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(nodeName, "p_drill", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(nodeName, "p_hover_skirt", StringComparison.OrdinalIgnoreCase)
                        || (isLeggedIk && (nodeName.StartsWith("p_leg_upper", StringComparison.OrdinalIgnoreCase)
                                        || nodeName.StartsWith("p_leg_lower", StringComparison.OrdinalIgnoreCase)));
                }

                mr.shadowCastingMode = cast ? ShadowCastingMode.On : ShadowCastingMode.Off;
                mr.receiveShadows = true;
            }
        }

        private static bool HasTrackScrollProp(Renderer renderer)
        {
            Material[] mats = renderer.sharedMaterials;
            for (int i = 0; mats != null && i < mats.Length; i++)
            {
                if (mats[i] != null && mats[i].HasProperty(PresentationMaterials.TrackScrollPropId))
                {
                    return true;
                }
            }
            return false;
        }

        // C2 连续往返缓冲：中部保持匀速巡航，两端 ramp 距离内用 sin² 速度曲线平滑减速至 0 并反向加速，消除 PingPong 折返阶跃冲击
        private static float EvalSoftPingPong(float distance, float range) => EvalSoftPingPong(distance, range, out _);

        private static float EvalSoftPingPong(float distance, float range, out float speedFactor)
        {
            if (range <= 0.1f)
            {
                speedFactor = 0f;
                return 0f;
            }

            float ramp = Mathf.Min(2.5f, range * 0.25f);
            float span = range + ramp;
            float period = span * 2f;
            float u = Mathf.Repeat(distance, period);
            bool reverse = u > span;
            float x = reverse ? (period - u) : u;
            float dir = reverse ? -1f : 1f;

            float pos;
            float spd;
            if (x < ramp)
            {
                float k = x / ramp;
                pos = 0.5f * ramp * (k - Mathf.Sin(k * Mathf.PI) / Mathf.PI);
                spd = 0.5f * (1f - Mathf.Cos(k * Mathf.PI));
            }
            else if (x > range)
            {
                float k = (span - x) / ramp;
                pos = range - 0.5f * ramp * (k - Mathf.Sin(k * Mathf.PI) / Mathf.PI);
                spd = 0.5f * (1f - Mathf.Cos(k * Mathf.PI));
            }
            else
            {
                pos = x - 0.5f * ramp;
                spd = 1f;
            }

            speedFactor = dir * spd;
            return pos;
        }

        private static float ResolveTrackTileLength(Renderer renderer)
        {
            Material[] mats = renderer.sharedMaterials;
            for (int i = 0; mats != null && i < mats.Length; i++)
            {
                if (mats[i] != null && mats[i].HasProperty(PresentationMaterials.TrackTileLengthPropId))
                {
                    float v = mats[i].GetFloat(PresentationMaterials.TrackTileLengthPropId);
                    if (v > 0.01f)
                    {
                        return Mathf.Clamp(v, 0.05f, 4f);
                    }
                }
            }
            return 0.36f;
        }

        private static float ResolveWheelRadius(Transform node, float fallback)
        {
            MeshFilter mf = node.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                float extY = mf.sharedMesh.bounds.extents.y;
                if (extY > 1e-4f)
                {
                    return Mathf.Clamp(extY, 0.06f, 0.45f);
                }
            }
            return fallback;
        }

        private static Transform FindDeep(Transform root, string exactName)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].name, exactName, StringComparison.OrdinalIgnoreCase))
                {
                    return all[i];
                }
            }
            return null;
        }

        private static void StripCollidersAndMarkDontSave(GameObject root)
        {
            Collider[] cols = root.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < cols.Length; i++)
            {
                if (cols[i] != null)
                {
                    Kill(cols[i]);
                }
            }
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                all[i].gameObject.hideFlags = HideFlags.DontSave;
            }
        }

        private static GameObject CreateDontSaveObject(string name, Transform parent)
        {
            var go = new GameObject(name);
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(parent, false);
            return go;
        }

        private static void Kill(Object o)
        {
            if (Application.isPlaying)
            {
                Destroy(o);
            }
            else
            {
                DestroyImmediate(o);
            }
        }
    }
}
