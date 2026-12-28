// M3 / PL-VEH-03a / PL-VEH-08 独立车辆动力学与六足 VAT 测试跑道沙盒（仅编辑器，不进构建）。
// 程序生成与 MicroReliefSurfaceSampler.CreateCompositeLab() 毫米级对齐的四车道测试跑道、
// 全量接入正式 3D 美术资产的四车道演示车、120 台正式载具同屏贴地悬挂压测区以及
// 100 台 4-Submesh PBR 六足 VAT 错峰齐步走展区（附 1 台静态原模近景对照机）；所有生成物带 HideFlags.DontSave。
using System;
using System.Collections.Generic;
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
    }

    /// <summary>
    /// M3 车辆动力学测试跑道台子：场景中只保存本组件，所有跑道网格、正式 3D 载具实例、灯光与相机均在运行时/编辑态生成并标记 DontSave。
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
        private const int LaneDemoKeyBase = 50000;
        private const int StressKeyBase = 60000;
        private const float WheelRadius = 0.25f;
        private const float MaxSteerDeg = 28f;

        private static readonly int VatPhasePropId = Shader.PropertyToID("_VatPhase");
        private static readonly int VatSpeedPropId = Shader.PropertyToID("_VatSpeed");
        private static readonly Quaternion ModelForwardToPlusZ = Quaternion.Euler(0f, -90f, 0f);

        [Header("Simulation Controls")]
        public bool Paused;
        [Range(0.05f, 1f)] public float SlowMotion = 1f;
        public LabCameraPreset CameraPreset = LabCameraPreset.Overview;
        public bool ShowHud = true;

        public Camera LabCamera { get; private set; }
        public int StressUnitCount { get; private set; }
        public int VatUnitCount { get; private set; }
        public bool VatUsingMergedAsset { get; private set; }
        public bool LaneDemosUsingFormalAssets { get; private set; }
        public bool StressZoneUsingFormalAssets { get; private set; }
        public Material SharedVatMaterial { get; private set; }
        public Material[] SharedVatMaterials { get; private set; } = Array.Empty<Material>();
        public Renderer[] VatRenderers { get; private set; } = Array.Empty<Renderer>();
        public VehicleGroundModule GroundModule { get; private set; }

        private Transform _content;
        private readonly List<Mesh> _ownedMeshes = new List<Mesh>(16);
        private readonly List<Object> _ownedAssets = new List<Object>(16);
        private readonly List<DemoVehicle> _laneDemos = new List<DemoVehicle>(8);
        private readonly List<DemoVehicle> _stressVehicles = new List<DemoVehicle>(StressUnitTargetCount);
        private float[] _vatPhases = Array.Empty<float>();
        private MaterialPropertyBlock _mpb;
        private double _simSeconds;
        private long _simTicks;
        private bool _moduleRegistered;
        private bool _prevVehGroundEnabled;
        private LabCameraPreset _appliedPreset = (LabCameraPreset)(-1);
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
            public Transform Root;
            public Transform BodyPivot;
            public Transform ModelNode;
            public WheelPart[] Wheels;
            public BeltPart[] Belts;
            public SpinnerPart[] Spinners;
            public Transform[] Thrusters;
            public Quaternion[] ThrusterBaseRots;
            public VehicleArchetype Archetype;
            public bool IsHover;
            public float LaneX;
            public float ZMin;
            public float ZMax;
            public float Speed;
            public float Phase;
            public float PrevZ;
            public float WheelAngleDeg;
            public float SpinAngleDeg;
        }

        private void OnEnable()
        {
            if (_content == null)
            {
                Build();
            }
        }

        private void OnDisable()
        {
            TeardownModule();
            if (gameObject.activeInHierarchy)
            {
                Clear();
            }
        }

        private void OnDestroy()
        {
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

        /// <summary>幂等构建全部跑道、正式 3D 演示车辆、120 台正式载具压测阵列与 100 台 4 材质六足 VAT 展区。</summary>
        public void Build()
        {
            Clear();
            _mpb ??= new MaterialPropertyBlock();

            _content = CreateDontSaveObject("[VehicleDynamicsLabContent]", transform).transform;
            SetupCameraAndLighting();
            BuildReferenceGrid();
            BuildCompositeTrackMeshes();
            BuildLaneDemoVehicles();
            BuildStress120Zone();
            BuildVat100Showcase();

            EnsureGroundModule(MicroReliefSurfaceSampler.CreateCompositeLab());
            ApplyCameraPreset(CameraPreset);
            RefreshVatPropertyBlocks(1f);
            StepSimulation(0f);
        }

        /// <summary>销毁全部程序生成物与临时网格，释放注册表中的台子车辆。</summary>
        public void Clear()
        {
            UnregisterLabVehicles();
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
            _stressVehicles.Clear();
            VatRenderers = Array.Empty<Renderer>();
            _vatPhases = Array.Empty<float>();
            SharedVatMaterial = null;
            SharedVatMaterials = Array.Empty<Material>();
            VatUsingMergedAsset = false;
            LaneDemosUsingFormalAssets = false;
            StressZoneUsingFormalAssets = false;
            StressUnitCount = 0;
            VatUnitCount = 0;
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
            RefreshVatPropertyBlocks(Paused ? 0f : Mathf.Clamp(SlowMotion, 0.05f, 1f));

            if (GroundModule != null && _moduleRegistered)
            {
                var frame = new PresentationFrame(clampedReal, gameDt, _simTicks / 60.0, _simTicks, alpha,
                    Paused, true, "vehicle_lab", LabCamera, 1f, SlowMotion, _simSeconds);
                GroundModule.Tick(frame);
            }

            _hudText = $"M3 Vehicle Dynamics Lab (Formal 3D Assets)\n" +
                       $"Paused={Paused}  SlowMo={SlowMotion:F2}  Preset={CameraPreset}\n" +
                       $"SimTime={_simSeconds:F2}s  GroundJobs={GroundModule?.LastJobCount ?? 0}  Stress={StressUnitCount} (Formal={StressZoneUsingFormalAssets})\n" +
                       $"VAT Units={VatUnitCount} (4-Submesh PBR={VatUsingMergedAsset})  Keys: 1-6 Camera, P Pause, H HUD";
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
                    LabCamera.fieldOfView = 44f;
                    LabCamera.transform.position = new Vector3(14f, 48f, -62f);
                    LabCamera.transform.LookAt(new Vector3(14f, 0.5f, -4f));
                    break;
                case LabCameraPreset.CompositeTrack:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(0f, 18f, -18f);
                    LabCamera.transform.LookAt(new Vector3(0f, 0.6f, 8.5f));
                    break;
                case LabCameraPreset.StepCloseUp:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 34f;
                    LabCamera.transform.position = new Vector3(10.8f, 3.4f, 0.8f);
                    LabCamera.transform.LookAt(new Vector3(4.2f, 0.55f, 5.8f));
                    break;
                case LabCameraPreset.VatLegion:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 38f;
                    LabCamera.transform.position = new Vector3(44f, 20f, -34f);
                    LabCamera.transform.LookAt(new Vector3(44f, 0.6f, 0f));
                    break;
                case LabCameraPreset.Stress120:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 44f;
                    LabCamera.transform.position = new Vector3(-4.8f, 36f, -68f);
                    LabCamera.transform.LookAt(new Vector3(-4.8f, 0.4f, -26f));
                    break;
                case LabCameraPreset.VatCloseUp:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 32f;
                    LabCamera.transform.position = new Vector3(26.2f, 2.65f, -21.2f);
                    LabCamera.transform.LookAt(new Vector3(26.2f, 0.55f, -15.5f));
                    break;
            }
        }

        private void OnGUI()
        {
            if (!Application.isPlaying || !ShowHud)
            {
                return;
            }

            if (Event.current.type == EventType.KeyDown)
            {
                switch (Event.current.keyCode)
                {
                    case KeyCode.Alpha1: ApplyCameraPreset(LabCameraPreset.Overview); break;
                    case KeyCode.Alpha2: ApplyCameraPreset(LabCameraPreset.CompositeTrack); break;
                    case KeyCode.Alpha3: ApplyCameraPreset(LabCameraPreset.StepCloseUp); break;
                    case KeyCode.Alpha4: ApplyCameraPreset(LabCameraPreset.VatLegion); break;
                    case KeyCode.Alpha5: ApplyCameraPreset(LabCameraPreset.Stress120); break;
                    case KeyCode.Alpha6: ApplyCameraPreset(LabCameraPreset.VatCloseUp); break;
                    case KeyCode.P: Paused = !Paused; break;
                    case KeyCode.H: ShowHud = !ShowHud; break;
                }
            }

            GUI.Box(new Rect(10f, 10f, 520f, 92f), GUIContent.none);
            GUI.Label(new Rect(20f, 16f, 500f, 80f), _hudText);
        }

        private void EnsureGroundModule(MicroReliefSurfaceSampler sampler)
        {
            if (GroundModule == null)
            {
                GroundModule = new VehicleGroundModule();
            }
            GroundModule.SetActiveSampler(sampler);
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
                VehicleGroundSystem.Unregister(_laneDemos[i].Key, this);
            }
            for (int i = 0; i < _stressVehicles.Count; i++)
            {
                VehicleGroundSystem.Unregister(_stressVehicles[i].Key, this);
            }
        }

        private void SetupCameraAndLighting()
        {
            GameObject camGo = CreateDontSaveObject("LabCamera", _content);
            LabCamera = camGo.AddComponent<Camera>();
            LabCamera.nearClipPlane = 0.1f;
            LabCamera.farClipPlane = 260f;
            LabCamera.clearFlags = CameraClearFlags.SolidColor;
            LabCamera.backgroundColor = new Color(0.13f, 0.15f, 0.18f);

            GameObject sunGo = CreateDontSaveObject("LabSun", _content);
            Light sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.65f;
            sun.color = new Color(1.0f, 0.96f, 0.90f);
            sun.shadows = LightShadows.Soft;
            sunGo.transform.rotation = Quaternion.Euler(48f, -35f, 0f);

            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.36f, 0.40f, 0.46f);
        }

        private void BuildReferenceGrid()
        {
            const int halfX = 60;
            const int halfZ = 34;
            int lineCount = (halfX * 2 + 1) + (halfZ * 2 + 1);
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
            go.AddComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Unlit, new Color(0.55f, 0.60f, 0.65f, 0.35f));
        }

        private void BuildCompositeTrackMeshes()
        {
            MicroReliefSurfaceSampler sampler = MicroReliefSurfaceSampler.CreateCompositeLab();
            // Four lanes matching MicroReliefSurfaceSampler.CreateCompositeLab():
            // [-20, -10) Flat, [-10, 0) Slope, [0, 10) Step015, [10, 20) Wave
            BuildLaneMesh("Lane_Flat", sampler, -20f, -10f, -2f, 20f, 10, 44, new Color(0.36f, 0.39f, 0.42f));
            BuildLaneMesh("Lane_Slope", sampler, -10f, 0f, -2f, 20f, 10, 64, new Color(0.38f, 0.42f, 0.36f));
            BuildLaneMesh("Lane_Step015", sampler, 0f, 10f, -2f, 20f, 10, 120, new Color(0.45f, 0.39f, 0.34f));
            BuildLaneMesh("Lane_Wave", sampler, 10f, 20f, -2f, 20f, 10, 120, new Color(0.34f, 0.41f, 0.47f));

            // Stress 120 flat floor (4.4m x 4.6m spacing, shifted left to x=-4.8 so rightmost col stays 4.8m clear of Vat100 reference)
            BuildFlatSlab("Stress120_Pad", new Vector3(-4.8f, -0.05f, -26.5f), new Vector3(58f, 0.1f, 50f), new Color(0.25f, 0.27f, 0.30f));
            // VAT 100 flat floor (3.6m spacing -> zero leg interpenetration + side-by-side static reference)
            BuildFlatSlab("Vat100_Pad", new Vector3(44f, -0.05f, 0f), new Vector3(42f, 0.1f, 44f), new Color(0.24f, 0.27f, 0.31f));
        }

        private void BuildLaneMesh(string name, MicroReliefSurfaceSampler sampler, float xMin, float xMax, float zMin, float zMax, int segX, int segZ, Color color)
        {
            int cols = segX + 1;
            int rows = segZ + 1;
            var verts = new Vector3[cols * rows];
            var uvs = new Vector2[cols * rows];
            var norms = new Vector3[cols * rows];
            var tris = new int[segX * segZ * 6];
            bool isStepLane = name.Contains("Step");

            for (int r = 0; r < rows; r++)
            {
                float z = Mathf.Lerp(zMin, zMax, (float)r / segZ);
                for (int c = 0; c < cols; c++)
                {
                    float x = Mathf.Lerp(xMin, xMax, (float)c / segX);
                    sampler.SampleSurface(new float2(x, z), out float h, out float3 n);
                    int idx = r * cols + c;
                    verts[idx] = new Vector3(x, h, z);
                    uvs[idx] = new Vector2((x - xMin) * 0.5f, (z - zMin) * 0.5f);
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
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject(name, _content);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            Material laneMat = CreateMetricTrackMaterial(name + "_Mat", color, isStepLane);
            go.AddComponent<MeshRenderer>().sharedMaterial = laneMat;

            // 在 0.15m 台阶跑道上升沿 (z=4) 与下降沿 (z=14) 叠加高对比度米制警示条，肉眼清晰可读台阶落差
            if (isStepLane)
            {
                BuildStepEdgeStrip(name + "_EdgeRise", 0.5f * (xMin + xMax), 4.0f, xMax - xMin, 0.155f);
                BuildStepEdgeStrip(name + "_EdgeFall", 0.5f * (xMin + xMax), 14.0f, xMax - xMin, 0.155f);
            }
        }

        private Material CreateMetricTrackMaterial(string matName, Color tint, bool isStepLane)
        {
            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true)
            {
                name = matName + "_GridTex",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 4,
                hideFlags = HideFlags.DontSave,
            };
            Color dark = new Color(tint.r * 0.84f, tint.g * 0.84f, tint.b * 0.84f, 1f);
            Color light = new Color(Mathf.Min(1f, tint.r * 1.12f), Mathf.Min(1f, tint.g * 1.12f), Mathf.Min(1f, tint.b * 1.12f), 1f);
            Color line = isStepLane
                ? new Color(0.92f, 0.78f, 0.34f, 1f)
                : new Color(Mathf.Min(1f, tint.r * 1.42f), Mathf.Min(1f, tint.g * 1.42f), Mathf.Min(1f, tint.b * 1.42f), 1f);

            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool majorLine = x < 3 || y < 3;
                    bool checker = ((x / 64) + (y / 64)) % 2 == 0;
                    pixels[y * size + x] = majorLine ? line : (checker ? light : dark);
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

        private void BuildStepEdgeStrip(string stripName, float centerX, float z, float width, float y)
        {
            var mesh = new Mesh { name = stripName + "_Mesh", hideFlags = HideFlags.DontSave };
            float hw = width * 0.5f;
            const float hz = 0.09f;
            mesh.vertices = new[]
            {
                new Vector3(-hw, 0f, -hz),
                new Vector3(hw, 0f, -hz),
                new Vector3(-hw, 0f, hz),
                new Vector3(hw, 0f, hz),
            };
            mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
            mesh.triangles = new[] { 0, 2, 1, 1, 2, 3 };
            mesh.RecalculateBounds();
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject(stripName, _content);
            go.transform.localPosition = new Vector3(centerX, y, z);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.92f, 0.72f, 0.18f));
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
            go.AddComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, color);
        }

        private void BuildLaneDemoVehicles()
        {
            Transform group = CreateDontSaveObject("TrackDemos", _content).transform;
            GameObject wheeledPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(WheeledPrefabPath);
            GameObject trackedPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(TrackedPrefabPath);
            GameObject burrowPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BurrowPrefabPath);
            GameObject hoverPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(HoverPrefabPath);
            GameObject weaponPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(DemoWeaponPrefabPath);

            var specs = new (string Name, float X, VehicleArchetype Arch, GameObject Prefab, bool IsHover, float Speed, float Phase, bool MountWeapon)[]
            {
                ("Demo_Flat_Wheeled", -15f, VehicleArchetype.Wheel, wheeledPrefab, false, 2.4f, 0.0f, true),
                ("Demo_Slope_Tracked", -5f, VehicleArchetype.Track, trackedPrefab, false, 1.8f, 0.35f, true),
                ("Demo_Step_Burrow", 5f, VehicleArchetype.Track, burrowPrefab, false, 1.6f, 0.24f, true),
                ("Demo_Wave_Hover", 15f, VehicleArchetype.Hover, hoverPrefab, true, 2.1f, 0.85f, true),
            };

            bool allFormal = true;
            for (int i = 0; i < specs.Length; i++)
            {
                var sp = specs[i];
                if (sp.Prefab == null)
                {
                    allFormal = false;
                }
                DemoVehicle v = CreateFormalVehicle(group, sp.Name, LaneDemoKeyBase + i, sp.Arch, sp.Prefab, sp.MountWeapon ? weaponPrefab : null, sp.IsHover);
                v.LaneX = sp.X;
                v.ZMin = 1f;
                v.ZMax = 16.5f;
                v.Speed = sp.Speed;
                v.Phase = sp.Phase;
                float initZ = Mathf.Lerp(v.ZMin, v.ZMax, 0.45f);
                v.PrevZ = initZ;
                v.Root.localPosition = new Vector3(sp.X, 0f, initZ);
                VehicleGroundSystem.Register(v.Key, this, 0.9f, 0.6f, v.Archetype, v.BodyPivot, v.Root);
                _laneDemos.Add(v);
            }
            LaneDemosUsingFormalAssets = allFormal;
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

                    DemoVehicle v = CreateFormalVehicle(group, $"Stress_{idx:D3}", StressKeyBase + idx, arch, prefab, null, isHover);
                    float x = -29.0f + c * 4.4f;
                    float z = -47.2f + r * 4.6f;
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
            Mesh mergedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(VatMergedMeshAssetPath);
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

            VatUsingMergedAsset = mergedMesh != null
                && mergedMesh.subMeshCount == mats.Length
                && allMatsLoaded;
            SharedVatMaterials = VatUsingMergedAsset ? mats : Array.Empty<Material>();
            SharedVatMaterial = VatUsingMergedAsset
                ? mats[0]
                : PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.48f, 0.66f, 0.80f));

            // 前排正前方并排放置 1 台原版 19 部件静态正式六足 Prefab，方便零距离对比 4 材质 PBR VAT 贴图一致性
            GameObject leggedRefPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(LeggedPrefabPath);
            if (leggedRefPrefab != null)
            {
                GameObject refGo = Instantiate(leggedRefPrefab, group, false);
                refGo.name = "LeggedStaticReference_Compare";
                refGo.transform.localPosition = new Vector3(24.2f, 0f, -15.5f);
                refGo.transform.localRotation = ModelForwardToPlusZ;
                refGo.transform.localScale = Vector3.one;
                StripCollidersAndMarkDontSave(refGo);
            }

            const int cols = 10;
            var renderers = new Renderer[VatUnitTargetCount];
            _vatPhases = new float[VatUnitTargetCount];

            for (int i = 0; i < VatUnitTargetCount; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float x = 27.8f + c * 3.6f;
                float z = -15.5f + r * 3.6f;

                GameObject go;
                if (VatUsingMergedAsset)
                {
                    go = CreateDontSaveObject($"LeggedVat_{i:D3}", group);
                    go.AddComponent<MeshFilter>().sharedMesh = mergedMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = SharedVatMaterials;
                    renderers[i] = mr;
                }
                else if (leggedRefPrefab != null)
                {
                    go = Instantiate(leggedRefPrefab, group, false);
                    go.name = $"LeggedStaticFallback_{i:D3}";
                    StripCollidersAndMarkDontSave(go);
                    renderers[i] = go.GetComponentInChildren<MeshRenderer>();
                }
                else
                {
                    go = CreateDontSaveObject($"LeggedMissing_{i:D3}", group);
                    renderers[i] = null;
                }

                go.transform.localPosition = new Vector3(x, 0f, z);
                go.transform.localRotation = ModelForwardToPlusZ; // Align +X forward to +Z lane
                // 0.25 起始相位让最前排 0 号对照机处于三足高抬 (+0.184m) 迈步帧，与静态参考机同框直观展示真实步态与贴图一致性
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
            bool isHover)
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
                instance.transform.localPosition = Vector3.zero;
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
                    if (r != null && (lower.Contains("p_track_belt") || HasTrackScrollProp(r)))
                    {
                        float tileLen = ResolveTrackTileLength(r);
                        belts.Add(new BeltPart { Renderer = r, TileLength = tileLen, Scroll = 0f });
                        r.GetPropertyBlock(_mpb);
                        _mpb.SetFloat(PresentationMaterials.TrackScrollPropId, 0f);
                        r.SetPropertyBlock(_mpb);
                        continue;
                    }

                    if (!lower.Contains("fender") && !lower.Contains("frame") && !lower.Contains("belt")
                        && (lower.Contains("sprocket") || lower.Contains("idler") || lower.Contains("wheel") || lower.Contains("roller")))
                    {
                        bool isTrackWheel = arch == VehicleArchetype.Track
                                            || lower.Contains("sprocket")
                                            || lower.Contains("idler")
                                            || lower.Contains("roller");
                        bool isFront = !isTrackWheel && (lower.Contains("_fl") || lower.Contains("_fr") || lower.Contains("front"));
                        float radius = ResolveWheelRadius(t, isTrackWheel ? 0.22f : WheelRadius);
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
            };
        }

        private void UpdateLaneDemos(float gameDt)
        {
            for (int i = 0; i < _laneDemos.Count; i++)
            {
                DemoVehicle v = _laneDemos[i];
                float range = Mathf.Max(0.1f, v.ZMax - v.ZMin);
                float ping = Mathf.PingPong((float)_simSeconds * v.Speed + v.Phase * range, range);
                float z = v.ZMin + ping;
                float signedSpeed = gameDt > 1e-5f ? (z - v.PrevZ) / gameDt : v.Speed;
                v.PrevZ = z;
                v.Root.localPosition = new Vector3(v.LaneX, 0f, z);

                DriveVehicleParts(v, gameDt, signedSpeed, Mathf.Sin((float)_simSeconds * 1.4f + i) * MaxSteerDeg * 0.45f, i);
            }
        }

        private void UpdateStressVehicles(float gameDt)
        {
            if (gameDt <= 0f)
            {
                return;
            }
            for (int i = 0; i < _stressVehicles.Count; i++)
            {
                DemoVehicle v = _stressVehicles[i];
                float z = v.ZMin + Mathf.Sin((float)_simSeconds * 0.8f + i * 0.23f) * 0.2f;
                float signedSpeed = (z - v.PrevZ) / gameDt;
                v.PrevZ = z;
                v.Root.localPosition = new Vector3(v.LaneX, 0f, z);
                DriveVehicleParts(v, gameDt, signedSpeed, 0f, i);
            }
        }

        private void DriveVehicleParts(DemoVehicle v, float gameDt, float signedSpeed, float steerDeg, int index)
        {
            if (gameDt > 0f && v.Belts != null && v.Belts.Length > 0)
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

            if (gameDt > 0f && v.Wheels != null && v.Wheels.Length > 0)
            {
                // 正式 Prefab 遵循 +X 车头、+Z 左轴：前进对应绕 +Z 负角滚动
                float deltaDeg = (signedSpeed * gameDt / WheelRadius) * Mathf.Rad2Deg;
                v.WheelAngleDeg = Mathf.Repeat(v.WheelAngleDeg - deltaDeg, 360f);
                Quaternion steerRot = Quaternion.AngleAxis(Mathf.Clamp(steerDeg, -MaxSteerDeg, MaxSteerDeg), Vector3.up);

                for (int w = 0; w < v.Wheels.Length; w++)
                {
                    WheelPart wp = v.Wheels[w];
                    if (wp.Node == null)
                    {
                        continue;
                    }
                    float wheelDelta = (signedSpeed * gameDt / wp.Radius) * Mathf.Rad2Deg;
                    wp.RollDeg = Mathf.Repeat(wp.RollDeg - wheelDelta, 360f);
                    v.Wheels[w] = wp;
                    Quaternion spin = Quaternion.AngleAxis(wp.RollDeg, Vector3.forward);
                    wp.Node.localRotation = (wp.IsFront && !wp.IsTrackWheel ? steerRot * spin : spin) * wp.BaseRot;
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
                float bob = Mathf.Sin((float)_simSeconds * 4.1f + index * 0.7f) * 0.06f;
                v.ModelNode.localPosition = new Vector3(0f, bob, 0f);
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

        private void RefreshVatPropertyBlocks(float speedFactor)
        {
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
                _mpb.Clear();
                _mpb.SetFloat(VatPhasePropId, _vatPhases[i]);
                _mpb.SetFloat(VatSpeedPropId, speedFactor);
                mr.SetPropertyBlock(_mpb);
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
