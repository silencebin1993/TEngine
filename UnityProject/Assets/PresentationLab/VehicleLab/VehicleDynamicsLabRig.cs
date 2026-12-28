// M3 / PL-VEH-03a / PL-VEH-08 独立车辆动力学与六足 VAT 测试跑道沙盒（仅编辑器，不进构建）。
// 程序生成与 MicroReliefSurfaceSampler.CreateCompositeLab() 毫米级对齐的四车道测试跑道、
// 120 台同屏贴地悬挂压测区以及 100 台六足 VAT 错峰齐步走展区；所有生成物带 HideFlags.DontSave。
using System.Collections.Generic;
using BinGames.Presentation;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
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
    }

    /// <summary>
    /// M3 车辆动力学测试跑道台子：场景中只保存本组件，所有跑道网格、车辆占位、灯光与相机均在运行时/编辑态程序生成并标记 DontSave。
    /// </summary>
    [ExecuteAlways]
    public sealed class VehicleDynamicsLabRig : MonoBehaviour
    {
        public const string VatMergedMeshAssetPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_vat_merged.asset";
        public const string VatMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_material.mat";
        public const int StressUnitTargetCount = 120;
        public const int VatUnitTargetCount = 100;
        private const int LaneDemoKeyBase = 50000;
        private const int StressKeyBase = 60000;

        private static readonly int VatPhasePropId = Shader.PropertyToID("_VatPhase");
        private static readonly int VatSpeedPropId = Shader.PropertyToID("_VatSpeed");

        [Header("Simulation Controls")]
        public bool Paused;
        [Range(0.05f, 1f)] public float SlowMotion = 1f;
        public LabCameraPreset CameraPreset = LabCameraPreset.Overview;
        public bool ShowHud = true;

        public Camera LabCamera { get; private set; }
        public int StressUnitCount { get; private set; }
        public int VatUnitCount { get; private set; }
        public bool VatUsingMergedAsset { get; private set; }
        public Material SharedVatMaterial { get; private set; }
        public Renderer[] VatRenderers { get; private set; } = new Renderer[0];
        public VehicleGroundModule GroundModule { get; private set; }

        private Transform _content;
        private readonly List<Mesh> _ownedMeshes = new List<Mesh>(16);
        private readonly List<DemoVehicle> _laneDemos = new List<DemoVehicle>(8);
        private readonly List<DemoVehicle> _stressVehicles = new List<DemoVehicle>(StressUnitTargetCount);
        private float[] _vatPhases = new float[0];
        private MaterialPropertyBlock _mpb;
        private double _simSeconds;
        private long _simTicks;
        private bool _moduleRegistered;
        private bool _prevVehGroundEnabled;
        private LabCameraPreset _appliedPreset = (LabCameraPreset)(-1);
        private string _hudText = string.Empty;

        private sealed class DemoVehicle
        {
            public int Key;
            public Transform Root;
            public Transform Body;
            public Transform[] Wheels;
            public VehicleArchetype Archetype;
            public float LaneX;
            public float ZMin;
            public float ZMax;
            public float Speed;
            public float Phase;
            public float WheelAngleDeg;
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

        /// <summary>幂等构建全部跑道、演示车辆、120 台压测阵列与 100 台六足 VAT 展区。</summary>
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
            _laneDemos.Clear();
            _stressVehicles.Clear();
            VatRenderers = new Renderer[0];
            _vatPhases = new float[0];
            SharedVatMaterial = null;
            VatUsingMergedAsset = false;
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
            _simTicks = (long)System.Math.Floor(_simSeconds * 60.0);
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

            _hudText = $"M3 Vehicle Dynamics Lab\n" +
                       $"Paused={Paused}  SlowMo={SlowMotion:F2}  Preset={CameraPreset}\n" +
                       $"SimTime={_simSeconds:F2}s  GroundJobs={GroundModule?.LastJobCount ?? 0}  Stress={StressUnitCount}\n" +
                       $"VAT Units={VatUnitCount}  MergedAsset={VatUsingMergedAsset}  Keys: 1-5 Camera, P Pause, H HUD";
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
                    LabCamera.fieldOfView = 42f;
                    LabCamera.transform.position = new Vector3(14f, 34f, -38f);
                    LabCamera.transform.LookAt(new Vector3(12f, 0.5f, 4f));
                    break;
                case LabCameraPreset.CompositeTrack:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 40f;
                    LabCamera.transform.position = new Vector3(-2f, 18f, -18f);
                    LabCamera.transform.LookAt(new Vector3(0f, 0.5f, 8f));
                    break;
                case LabCameraPreset.StepCloseUp:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 35f;
                    LabCamera.transform.position = new Vector3(9.5f, 2.2f, 0.5f);
                    LabCamera.transform.LookAt(new Vector3(5.0f, 0.25f, 6.2f));
                    break;
                case LabCameraPreset.VatLegion:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 38f;
                    LabCamera.transform.position = new Vector3(38f, 14f, -22f);
                    LabCamera.transform.LookAt(new Vector3(38f, 0.6f, 2f));
                    break;
                case LabCameraPreset.Stress120:
                    LabCamera.orthographic = false;
                    LabCamera.fieldOfView = 42f;
                    LabCamera.transform.position = new Vector3(0f, 22f, -38f);
                    LabCamera.transform.LookAt(new Vector3(0f, 0.2f, -14f));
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
                    case KeyCode.P: Paused = !Paused; break;
                    case KeyCode.H: ShowHud = !ShowHud; break;
                }
            }

            GUI.Box(new Rect(10f, 10f, 440f, 92f), GUIContent.none);
            GUI.Label(new Rect(20f, 16f, 420f, 80f), _hudText);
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
            LabCamera.backgroundColor = new Color(0.14f, 0.16f, 0.19f);

            GameObject sunGo = CreateDontSaveObject("LabSun", _content);
            Light sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.2f;
            sun.color = new Color(1.0f, 0.96f, 0.90f);
            sunGo.transform.rotation = Quaternion.Euler(48f, -35f, 0f);
        }

        private void BuildReferenceGrid()
        {
            const int halfX = 60;
            const int halfZ = 32;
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
            BuildLaneMesh("Lane_Flat", sampler, -20f, -10f, -2f, 20f, 10, 44, new Color(0.42f, 0.45f, 0.48f));
            BuildLaneMesh("Lane_Slope", sampler, -10f, 0f, -2f, 20f, 10, 64, new Color(0.46f, 0.50f, 0.43f));
            BuildLaneMesh("Lane_Step015", sampler, 0f, 10f, -2f, 20f, 10, 120, new Color(0.55f, 0.46f, 0.38f));
            BuildLaneMesh("Lane_Wave", sampler, 10f, 20f, -2f, 20f, 10, 120, new Color(0.40f, 0.49f, 0.56f));

            // Stress 120 flat floor
            BuildFlatSlab("Stress120_Pad", new Vector3(0f, -0.05f, -14f), new Vector3(44f, 0.1f, 22f), new Color(0.27f, 0.29f, 0.32f));
            // VAT 100 flat floor
            BuildFlatSlab("Vat100_Pad", new Vector3(38f, -0.05f, 2f), new Vector3(30f, 0.1f, 30f), new Color(0.25f, 0.28f, 0.33f));
        }

        private void BuildLaneMesh(string name, MicroReliefSurfaceSampler sampler, float xMin, float xMax, float zMin, float zMax, int segX, int segZ, Color color)
        {
            int cols = segX + 1;
            int rows = segZ + 1;
            var verts = new Vector3[cols * rows];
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
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            _ownedMeshes.Add(mesh);

            GameObject go = CreateDontSaveObject(name, _content);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, color);
        }

        private void BuildFlatSlab(string name, Vector3 pos, Vector3 scale, Color color)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(_content, false);
            go.transform.localPosition = pos;
            go.transform.localScale = scale;
            go.hideFlags = HideFlags.DontSave;
            go.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, color);
            RemoveCollider(go);
        }

        private void BuildLaneDemoVehicles()
        {
            Transform group = CreateDontSaveObject("TrackDemos", _content).transform;
            var specs = new (string Name, float X, VehicleArchetype Arch, Color Col, float Speed, float Phase)[]
            {
                ("Demo_Flat_Wheel", -15f, VehicleArchetype.Wheel, new Color(0.28f, 0.65f, 0.85f), 2.4f, 0.0f),
                ("Demo_Slope_Track", -5f, VehicleArchetype.Track, new Color(0.75f, 0.56f, 0.24f), 1.8f, 0.4f),
                ("Demo_Step_Track", 5f, VehicleArchetype.Track, new Color(0.82f, 0.36f, 0.28f), 1.6f, 0.8f),
                ("Demo_Wave_Hover", 15f, VehicleArchetype.Hover, new Color(0.36f, 0.78f, 0.58f), 2.1f, 1.2f),
            };

            for (int i = 0; i < specs.Length; i++)
            {
                var sp = specs[i];
                DemoVehicle v = CreateProxyVehicle(group, sp.Name, LaneDemoKeyBase + i, sp.Arch, sp.Col, true);
                v.LaneX = sp.X;
                v.ZMin = 1f;
                v.ZMax = 16.5f;
                v.Speed = sp.Speed;
                v.Phase = sp.Phase;
                v.Root.localPosition = new Vector3(sp.X, 0f, Mathf.Lerp(v.ZMin, v.ZMax, 0.5f));
                VehicleGroundSystem.Register(v.Key, this, 0.9f, 0.6f, v.Archetype, v.Body, v.Root);
                _laneDemos.Add(v);
            }
        }

        private void BuildStress120Zone()
        {
            Transform group = CreateDontSaveObject("Stress120Zone", _content).transform;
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
                    var arch = (VehicleArchetype)(idx % 3);
                    Color col = arch == VehicleArchetype.Track
                        ? new Color(0.68f, 0.52f, 0.28f)
                        : arch == VehicleArchetype.Wheel
                            ? new Color(0.34f, 0.60f, 0.78f)
                            : new Color(0.40f, 0.72f, 0.58f);

                    DemoVehicle v = CreateProxyVehicle(group, $"Stress_{idx:D3}", StressKeyBase + idx, arch, col, false);
                    float x = -18.5f + c * 3.3f;
                    float z = -22.5f + r * 2.0f;
                    v.LaneX = x;
                    v.ZMin = z;
                    v.ZMax = z;
                    v.Root.localPosition = new Vector3(x, 0f, z);
                    VehicleGroundSystem.Register(v.Key, this, 0.7f, 0.5f, arch, v.Body, v.Root);
                    _stressVehicles.Add(v);
                    idx++;
                }
            }
            StressUnitCount = _stressVehicles.Count;
        }

        private void BuildVat100Showcase()
        {
            Transform group = CreateDontSaveObject("Vat100Legion", _content).transform;
            Mesh mergedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(VatMergedMeshAssetPath);
            Material vatMat = AssetDatabase.LoadAssetAtPath<Material>(VatMaterialAssetPath);
            VatUsingMergedAsset = mergedMesh != null && vatMat != null;
            SharedVatMaterial = VatUsingMergedAsset
                ? vatMat
                : PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.48f, 0.66f, 0.80f));

            const int cols = 10;
            var renderers = new Renderer[VatUnitTargetCount];
            _vatPhases = new float[VatUnitTargetCount];

            for (int i = 0; i < VatUnitTargetCount; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float x = 26.5f + c * 2.5f;
                float z = -9.5f + r * 2.5f;

                GameObject go;
                if (VatUsingMergedAsset)
                {
                    go = CreateDontSaveObject($"LeggedVat_{i:D3}", group);
                    go.AddComponent<MeshFilter>().sharedMesh = mergedMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = SharedVatMaterial;
                    renderers[i] = mr;
                }
                else
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                    go.name = $"LeggedVatFallback_{i:D3}";
                    go.transform.SetParent(group, false);
                    go.transform.localScale = new Vector3(0.8f, 0.6f, 0.8f);
                    go.hideFlags = HideFlags.DontSave;
                    RemoveCollider(go);
                    var mr = go.GetComponent<MeshRenderer>();
                    mr.sharedMaterial = SharedVatMaterial;
                    renderers[i] = mr;
                }

                go.transform.localPosition = new Vector3(x, VatUsingMergedAsset ? 0f : 0.6f, z);
                go.transform.localRotation = Quaternion.Euler(0f, -90f, 0f); // Align +X forward to +Z lane
                _vatPhases[i] = (i * 0.137f) % 1f;
            }

            VatRenderers = renderers;
            VatUnitCount = renderers.Length;
        }

        private DemoVehicle CreateProxyVehicle(Transform parent, string name, int key, VehicleArchetype arch, Color bodyColor, bool addWheels)
        {
            GameObject root = CreateDontSaveObject(name, parent);
            GameObject body = GameObject.CreatePrimitive(PrimitiveType.Cube);
            body.name = "p_hull";
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.45f, 0f);
            body.transform.localScale = new Vector3(1.1f, 0.48f, 1.75f);
            body.hideFlags = HideFlags.DontSave;
            RemoveCollider(body);
            body.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, bodyColor);

            Transform[] wheels = System.Array.Empty<Transform>();
            if (addWheels)
            {
                Material dark = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.18f, 0.19f, 0.21f));
                var offsets = new[]
                {
                    new Vector3(-0.62f, 0.22f, 0.58f),
                    new Vector3(0.62f, 0.22f, 0.58f),
                    new Vector3(-0.62f, 0.22f, -0.58f),
                    new Vector3(0.62f, 0.22f, -0.58f),
                };
                wheels = new Transform[offsets.Length];
                for (int i = 0; i < offsets.Length; i++)
                {
                    GameObject w = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                    w.name = $"p_wheel_{i}";
                    w.transform.SetParent(body.transform, false);
                    w.transform.localPosition = new Vector3(offsets[i].x / 1.1f, -0.45f, offsets[i].z / 1.75f);
                    w.transform.localRotation = Quaternion.Euler(0f, 0f, 90f);
                    w.transform.localScale = new Vector3(0.40f, 0.14f, 0.40f);
                    w.hideFlags = HideFlags.DontSave;
                    RemoveCollider(w);
                    w.GetComponent<MeshRenderer>().sharedMaterial = dark;
                    wheels[i] = w.transform;
                }
            }

            return new DemoVehicle
            {
                Key = key,
                Root = root.transform,
                Body = body.transform,
                Wheels = wheels,
                Archetype = arch,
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
                v.Root.localPosition = new Vector3(v.LaneX, 0f, z);
                if (gameDt > 0f && v.Wheels.Length > 0)
                {
                    v.WheelAngleDeg += v.Speed * gameDt * 180f;
                    Quaternion spin = Quaternion.Euler(v.WheelAngleDeg, 0f, 90f);
                    for (int w = 0; w < v.Wheels.Length; w++)
                    {
                        v.Wheels[w].localRotation = spin;
                    }
                }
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
                float sway = Mathf.Sin((float)_simSeconds * 0.8f + i * 0.23f) * 0.2f;
                v.Root.localPosition = new Vector3(v.LaneX, 0f, v.ZMin + sway);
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

        private static GameObject CreateDontSaveObject(string name, Transform parent)
        {
            var go = new GameObject(name);
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(parent, false);
            return go;
        }

        private static void RemoveCollider(GameObject go)
        {
            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                Kill(col);
            }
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
