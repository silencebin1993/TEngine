// M3 / PL-VEH-03a / PL-VEH-06 / PL-VEH-08 车辆贴地悬挂、四类行走机构与六足 VAT 量化自检、场景构建及离屏拍图（无 [MenuItem]）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BinGames.EditorTools.FeatureArt;
using BinGames.Presentation;
using BinGames.PresentationLab;
using GameLogic.Campaign.Regions;
using GameLogic.View;
using GameLogic.View.Presentation;
using GameLogic.View.Presentation.Art;
using GameLogic.View.Presentation.Vehicle;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using static GameLogic.EditorTools.PresentationValidate;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class VehicleDynamicsValidate
    {
        public const string DynamicsLabScenePath = "Assets/PresentationLab/Scenes/VehicleDynamicsLab.unity";
        public const string EvidenceDir = "f:/Project/BinGames/production/qa/evidence/art_integration_m3";
        public const int ShotWidth = 1280;
        public const int ShotHeight = 720;
        public const float MagentaMaxRatio = 0.005f;
        private const float FixedDt = 1f / 60f;

        private static readonly string[] AllTrackedPrefabPaths =
        {
            "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab",
            "Assets/GameRes/Raw/Actor/Machine/mch_player_colossus_base/mch_player_colossus_base.prefab",
            "Assets/GameRes/Raw/Actor/Machine/mch_player_burrow_base/mch_player_burrow_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_armor_machine_base/enm_foundry_armor_machine_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_loader_base/enm_foundry_loader_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_mine_layer_base/enm_foundry_mine_layer_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_repair_machine_base/enm_foundry_repair_machine_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_siege_elite_base/enm_foundry_siege_elite_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_overclocked_compute_node_base/enm_overclocked_compute_node_base.prefab",
        };

        [Serializable]
        private sealed class ShotReport
        {
            public string preset;
            public string file;
            public float magentaRatio;
            public float blackRatio;
            public bool passed;
            public string error;
        }

        [Serializable]
        private sealed class CaptureReport
        {
            public string device;
            public string colorSpace;
            public int width;
            public int height;
            public int stressUnitCount;
            public int vatUnitCount;
            public bool vatUsingMergedAsset;
            public int vatVertexCount;
            public int passed;
            public int failed;
            public List<ShotReport> shots = new List<ShotReport>();
        }

        public static void Run()
        {
            CheckFeatureRegistration();
            CheckFlatEquivalence();
            CheckMicroReliefAndStepClearance();
            CheckFourLocomotionDriversAndVat();
            CheckPerfAndZeroAlloc120();
            CheckSimHashOnOff();
            CheckBigReliefMultiChassisLab();
            CheckChassisDeformationAndObstacles();
            CheckLeggedGaitProbes();
        }

        // ── 8. 六足步态定量：VAT 位移锁相 + 实战 IK 锁脚（滑步 mm / 跨距 / 抬脚 / 邻脚 / 帧跳变 / 零 GC），详见 LeggedGaitValidate ──

        private static void CheckLeggedGaitProbes()
        {
            LeggedGaitValidate.RunNumericProbes(Expect, Line);
        }

        // ── 0. 登记一致性检查 ──

        private static void CheckFeatureRegistration()
        {
            Expect(PresentationFeatureRegistry.IsRegistered(PresentationFeatureRegistry.VehGroundId),
                "pl.vehground 已在 PresentationFeatureRegistry 登记");
            Expect(PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId) == PresentationBranch.IsPL,
                $"pl.vehground 默认值符合分支策略（IsPL={PresentationBranch.IsPL}）");
        }

        // ── 1. 全 0 平地等价性与根位置不变性 ──

        private static void CheckFlatEquivalence()
        {
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, false);
            VehicleRigSystem.Clear();
            VehicleGroundSystem.Clear();

            var rigMod = new VehicleRigModule();
            var groundMod = new VehicleGroundModule();
            var created = new List<GameObject>();
            try
            {
                var archs = new[] { VehicleArchetype.Track, VehicleArchetype.Wheel, VehicleArchetype.Hover };
                var roots = new Transform[archs.Length];
                var bodyA = new Transform[archs.Length];
                var bodyB = new Transform[archs.Length];
                var basePos = new Vector3[archs.Length];

                // 先只跑旧 VehicleRigModule 记录基准轨迹
                PresentationHost.Register(rigMod);
                for (int i = 0; i < archs.Length; i++)
                {
                    GameObject root = new GameObject($"veh_eq_{i}");
                    created.Add(root);
                    Transform a = new GameObject("Silhouette").transform;
                    Transform b = new GameObject("MorphRig").transform;
                    a.SetParent(root.transform, false);
                    b.SetParent(root.transform, false);
                    basePos[i] = new Vector3(i * 4f, 0f, 0f);
                    root.transform.position = basePos[i];
                    roots[i] = root.transform;
                    bodyA[i] = a;
                    bodyB[i] = b;
                    VehicleRigSystem.Register(1000 + i, root, null, -1, archs[i], a, b);
                }

                const int frames = 60;
                var refPosA = new Vector3[frames, archs.Length];
                var refRotA = new Quaternion[frames, archs.Length];
                double t = 10.0;
                for (int f = 0; f < frames; f++)
                {
                    double z = f * 0.08;
                    for (int i = 0; i < archs.Length; i++)
                    {
                        var p = new double2(i * 4.0, z);
                        var prev = new double2(i * 4.0, Math.Max(0.0, z - 0.08));
                        VehicleRigSystem.SetSyntheticInput(1000 + i, prev, p, new float2(0f, 1f), false);
                        roots[i].position = new Vector3(i * 4f, 0f, (float)z);
                    }
                    t += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, f + 1, 0f, false, true, "eq", null, 1f, 1f, t));
                    for (int i = 0; i < archs.Length; i++)
                    {
                        refPosA[f, i] = bodyA[i].localPosition;
                        refRotA[f, i] = bodyA[i].localRotation;
                    }
                }

                // 重置并同时启用 VehicleRigModule + VehicleGroundModule（FlatSurfaceSampler）
                PresentationHost.Unregister(rigMod);
                VehicleRigSystem.Clear();
                for (int i = 0; i < archs.Length; i++)
                {
                    bodyA[i].localPosition = Vector3.zero;
                    bodyA[i].localRotation = Quaternion.identity;
                    bodyB[i].localPosition = Vector3.zero;
                    bodyB[i].localRotation = Quaternion.identity;
                    roots[i].position = basePos[i];
                    VehicleRigSystem.Register(1000 + i, created[i], null, -1, archs[i], bodyA[i], bodyB[i]);
                }

                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
                groundMod.SetActiveSampler(default(FlatSurfaceSampler));
                PresentationHost.Register(rigMod);
                PresentationHost.Register(groundMod);

                float maxPosErr = 0f;
                float maxRotErr = 0f;
                float maxRootDrift = 0f;
                t = 10.0;
                for (int f = 0; f < frames; f++)
                {
                    double z = f * 0.08;
                    for (int i = 0; i < archs.Length; i++)
                    {
                        var p = new double2(i * 4.0, z);
                        var prev = new double2(i * 4.0, Math.Max(0.0, z - 0.08));
                        VehicleRigSystem.SetSyntheticInput(1000 + i, prev, p, new float2(0f, 1f), false);
                        roots[i].position = new Vector3(i * 4f, 0f, (float)z);
                    }
                    t += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, f + 1, 0f, false, true, "eq", null, 1f, 1f, t));
                    for (int i = 0; i < archs.Length; i++)
                    {
                        maxPosErr = Mathf.Max(maxPosErr, Vector3.Distance(refPosA[f, i], bodyA[i].localPosition));
                        maxRotErr = Mathf.Max(maxRotErr, QuaternionMaxCompDiff(refRotA[f, i], bodyA[i].localRotation));
                        var expectedRoot = new Vector3(i * 4f, 0f, (float)z);
                        maxRootDrift = Mathf.Max(maxRootDrift, Vector3.Distance(roots[i].position, expectedRoot));
                    }
                }

                Expect(maxPosErr <= 1e-4f && maxRotErr <= 1e-4f,
                    $"全 0 平地等价：与旧 VehicleRigSystem 逐帧位置误差 {maxPosErr:E2}、旋转误差 {maxRotErr:E2}（均 ≤ 1e-4）");
                Expect(maxRootDrift <= 1e-6f,
                    $"根位置恒等于 sim 插值位置（最大偏移 {maxRootDrift:E2} m，≤ 1e-6）");
            }
            finally
            {
                PresentationHost.Unregister(groundMod);
                PresentationHost.Unregister(rigMod);
                VehicleGroundSystem.Clear();
                VehicleRigSystem.Clear();
                PresentationFeatureRegistry.ResetToDefaults();
                foreach (GameObject g in created)
                {
                    if (g != null) Object.DestroyImmediate(g);
                }
            }
        }

        // ── 2. 微地形限幅 [-0.12, 0]、0.15 台阶净空 >= -0.02 m 与停稳阻尼 ──

        private static void CheckMicroReliefAndStepClearance()
        {
            // 2a. ClampMicroReliefDepth & MicroReliefField 限幅校验
            float[] probes = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2.5f, 0.1f, 0f, -0.05f, -0.12f, -1.8f };
            bool clampOk = true;
            for (int i = 0; i < probes.Length; i++)
            {
                float c = MicroReliefSurfaceSampler.ClampMicroReliefDepth(probes[i]);
                if (!float.IsFinite(c) || c < -0.12f - 1e-6f || c > 1e-6f)
                {
                    clampOk = false;
                }
            }

            MicroReliefField.Reset();
            bool defaultZero = MicroReliefField.ComputeVisualOffset(new float2(3.7f, -9.2f)) == 0f;
            MicroReliefField.Configure(true, 0.25f, 0.8f, new float2(1.2f, -0.4f));
            bool fieldBounded = true;
            float minField = 0f, maxField = 0f;
            for (int ix = 0; ix < 10; ix++)
            {
                for (int iz = 0; iz < 10; iz++)
                {
                    float y = MicroReliefField.ComputeVisualOffset(new float2(ix * 1.7f - 8f, iz * 1.3f - 6f));
                    minField = Mathf.Min(minField, y);
                    maxField = Mathf.Max(maxField, y);
                    if (!float.IsFinite(y) || y < -0.12f - 1e-5f || y > 1e-5f)
                    {
                        fieldBounded = false;
                    }
                }
            }
            MicroReliefField.Reset();
            Expect(clampOk && defaultZero && fieldBounded,
                $"微地形下凹限幅 [-0.12m, 0m]：边界点 clamp={clampOk}、默认关闭=0 ({defaultZero})、开启抽样范围 [{minField:F4}, {maxField:F4}]");

            // 2b. 过 0.15m 台阶车底净空 >= -0.02 m 及停稳 0.5s 内 |Δ俯仰| <= 0.2°/帧
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
            VehicleGroundSystem.Clear();
            var groundMod = new VehicleGroundModule();
            GameObject root = new GameObject("veh_step_test");
            Transform body = new GameObject("p_hull").transform;
            body.SetParent(root.transform, false);
            try
            {
                const int key = 2001;
                groundMod.SetActiveSampler(MicroReliefSurfaceSampler.CreateStep(0.15f, 4f, 14f, 0.04f, 0));
                PresentationHost.Register(groundMod);
                VehicleGroundSystem.Register(key, root, 0.8f, 0.55f, VehicleArchetype.Track, body, root.transform);

                float minClearance = float.MaxValue;
                float maxAbsPitch = 0f;
                float maxAbsRoll = 0f;
                double t = 20.0;
                for (int f = 0; f < 180; f++)
                {
                    float z = 2f + (f / 179f) * 6f; // 2m -> 8m 穿过 4m 处的 0.15m 台阶
                    root.transform.position = new Vector3(0f, 0f, z);
                    t += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, f + 1, 0f, false, true, "step", null, 1f, 1f, t));
                    if (VehicleGroundSystem.TryGetGroundPose(key, out VehicleGroundPose pose) && pose.Valid != 0)
                    {
                        minClearance = Mathf.Min(minClearance, pose.UnderbodyClearance);
                        maxAbsPitch = Mathf.Max(maxAbsPitch, Mathf.Abs(pose.GroundPitchDeg));
                        maxAbsRoll = Mathf.Max(maxAbsRoll, Mathf.Abs(pose.GroundRollDeg));
                    }
                }

                // 停稳 0.5s 预热，再观察 0.5s 内的逐帧俯仰变化与高频抖动（符号反转次数）
                root.transform.position = new Vector3(0f, 0f, 8f);
                for (int f = 0; f < 30; f++)
                {
                    t += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, 200 + f, 0f, false, true, "step", null, 1f, 1f, t));
                }

                float prevPitch = 0f;
                float prevDelta = 0f;
                float maxDeltaPitch = 0f;
                int reversals = 0;
                for (int f = 0; f < 30; f++)
                {
                    t += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, 240 + f, 0f, false, true, "step", null, 1f, 1f, t));
                    VehicleGroundSystem.TryGetGroundPose(key, out VehicleGroundPose pose);
                    if (f > 0)
                    {
                        float d = pose.GroundPitchDeg - prevPitch;
                        maxDeltaPitch = Mathf.Max(maxDeltaPitch, Mathf.Abs(d));
                        if (Mathf.Abs(d) > 1e-3f && Mathf.Abs(prevDelta) > 1e-3f && Mathf.Sign(d) != Mathf.Sign(prevDelta))
                        {
                            reversals++;
                        }
                        prevDelta = d;
                    }
                    prevPitch = pose.GroundPitchDeg;
                }

                Expect(minClearance >= -0.02f && maxAbsPitch <= 12.01f && maxAbsRoll <= 8.01f,
                    $"过 0.15 格台阶净空与限角：最小净空 {minClearance:F4} m（≥ -0.02）、最大 |俯仰| {maxAbsPitch:F2}°（≤ 12°）、最大 |侧倾| {maxAbsRoll:F2}°（≤ 8°）");
                Expect(maxDeltaPitch <= 0.2f && reversals <= 1,
                    $"停稳 0.5 s 后阻尼收敛：最大 |Δ俯仰| {maxDeltaPitch:F4}°/帧（≤ 0.2°）、方向反转 {reversals} 次（无高频抖动）");
            }
            finally
            {
                PresentationHost.Unregister(groundMod);
                VehicleGroundSystem.Clear();
                PresentationFeatureRegistry.ResetToDefaults();
                Object.DestroyImmediate(root);
            }
        }

        // ── 3. 四类通用驱动器 + 六足 VAT（27174 顶点、偏移 0、100 台错峰无克隆材质） ──

        private static void CheckFourLocomotionDriversAndVat()
        {
            var cleanup = new List<GameObject>();
            try
            {
                // 3a. 轮式：滚动 + 转向限 ±35°
                var wheeledRoot = new GameObject("drv_wheeled");
                cleanup.Add(wheeledRoot);
                var wfl = new GameObject("p_wheel_fl").transform; wfl.SetParent(wheeledRoot.transform, false); wfl.localPosition = new Vector3(1f, 0f, 0.6f);
                var wfr = new GameObject("p_wheel_fr").transform; wfr.SetParent(wheeledRoot.transform, false); wfr.localPosition = new Vector3(1f, 0f, -0.6f);
                var wrl = new GameObject("p_wheel_rl").transform; wrl.SetParent(wheeledRoot.transform, false); wrl.localPosition = new Vector3(-1f, 0f, 0.6f);
                var wrr = new GameObject("p_wheel_rr").transform; wrr.SetParent(wheeledRoot.transform, false); wrr.localPosition = new Vector3(-1f, 0f, -0.6f);
                var wd = new WheeledLocomotionDriver();
                wd.Bind(wheeledRoot.transform, 0.25f);
                wd.Update(0.1f, new VehicleRigSignals { MoveSpeed = 4f, SteerAngle = 60f });
                float frontYaw = Mathf.Abs(Mathf.DeltaAngle(0f, wfl.localEulerAngles.y));
                bool wheelOk = wd.WheelCount == 4 && wd.FrontWheelCount == 2 &&
                               Mathf.Abs(wd.RollAngleDeg) > 10f &&
                               Mathf.Abs(wd.LastSteerAngleDeg - 35f) <= 0.05f &&
                               frontYaw <= 35.1f;
                Expect(wheelOk, $"轮式驱动器：轮数={wd.WheelCount}(前={wd.FrontWheelCount})、滚动={wd.RollAngleDeg:F1}°、转向钳制={wd.LastSteerAngleDeg:F1}°（限 ±35°）");

                // 3b. 履带：差速滚速（右转左快右慢）+ 带面 UV 滚动差速 + 零克隆复位
                TrackedLocomotionDriver.ComputeDifferentialSpeeds(2f, 90f, 0.6f, out float ls, out float rs);
                var trackRoot = new GameObject("drv_tracked");
                cleanup.Add(trackRoot);
                var rl = new GameObject("p_wheel_l0").transform; rl.SetParent(trackRoot.transform, false); rl.localPosition = new Vector3(0f, 0f, 0.6f);
                var rr = new GameObject("p_wheel_r0").transform; rr.SetParent(trackRoot.transform, false); rr.localPosition = new Vector3(0f, 0f, -0.6f);
                var td = new TrackedLocomotionDriver();
                td.Bind(trackRoot.transform, 0.22f, 0.6f);
                td.Update(0.1f, new VehicleRigSignals { MoveSpeed = 2f, TurnRate = 90f });
                float leftDelta = Mathf.Abs(Mathf.DeltaAngle(0f, td.LeftRollAngleDeg));
                float rightDelta = Mathf.Abs(Mathf.DeltaAngle(0f, td.RightRollAngleDeg));
                bool trackOk = ls > rs && leftDelta > rightDelta && td.LeftBeltScroll > td.RightBeltScroll && td.RightBeltScroll > 0f;
                Expect(trackOk, $"履带差速驱动器：右转左速 {ls:F2} > 右速 {rs:F2} m/s，滚角 |Δ左|={leftDelta:F1}° > |Δ右|={rightDelta:F1}°，带面滚动 左={td.LeftBeltScroll:F3} > 右={td.RightBeltScroll:F3}");

                // 3c. 悬浮起伏 + 掘进钻头自旋
                var hoverRoot = new GameObject("drv_hover");
                cleanup.Add(hoverRoot);
                var body = new GameObject("p_hull").transform; body.SetParent(hoverRoot.transform, false);
                var cutter = new GameObject("rotary_cutter_head").transform; cutter.SetParent(body, false);
                var hd = new HoverBurrowLocomotionDriver();
                hd.Bind(hoverRoot.transform, body, true);
                float minY = float.MaxValue, maxY = float.MinValue;
                for (int i = 0; i < 60; i++)
                {
                    hd.Update(FixedDt, new VehicleRigSignals { MoveSpeed = 2f });
                    minY = Mathf.Min(minY, hd.CurrentBobOffsetY);
                    maxY = Mathf.Max(maxY, hd.CurrentBobOffsetY);
                }
                bool hoverOk = hd.SpinnerCount == 1 && (maxY - minY) > 0.02f && hd.CurrentSpinAngleDeg > 100f;
                Expect(hoverOk, $"悬浮+掘进驱动器：起伏跨度 {maxY - minY:F4} m、钻头数={hd.SpinnerCount}、累计自旋={hd.CurrentSpinAngleDeg:F1}°");

                // 3d. 六足 VAT：4-Submesh merged.asset（机身/上腿/下腿/脚掌各自绑定原 PBR 贴图 + UV2 索引 0..27173）+ 4 共享材质零克隆
                Mesh merged = AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
                var vatMats = new Material[LeggedVatDriver.VatMaterialAssetPaths.Length];
                var baseMaps = new HashSet<Texture>();
                bool allMatsPresent = true;
                bool allMatsInstanced = true;
                bool allOffsetsZero = true;
                bool allPbrMapsBound = true;
                for (int m = 0; m < vatMats.Length; m++)
                {
                    Material mat = AssetDatabase.LoadAssetAtPath<Material>(LeggedVatDriver.VatMaterialAssetPaths[m]);
                    vatMats[m] = mat;
                    if (mat == null)
                    {
                        allMatsPresent = false;
                        allMatsInstanced = false;
                        allOffsetsZero = false;
                        allPbrMapsBound = false;
                        continue;
                    }
                    if (!mat.enableInstancing) allMatsInstanced = false;
                    float vo = mat.HasProperty("_VatVertexOffset") ? mat.GetFloat("_VatVertexOffset") : float.NaN;
                    if (float.IsNaN(vo) || Mathf.Abs(vo) > 1e-6f) allOffsetsZero = false;
                    Texture bm = mat.HasProperty("_BaseMap") ? mat.GetTexture("_BaseMap") : null;
                    Texture nm = mat.HasProperty("_BumpMap") ? mat.GetTexture("_BumpMap") : null;
                    Texture ms = mat.HasProperty("_MetallicGlossMap") ? mat.GetTexture("_MetallicGlossMap") : null;
                    Texture ao = mat.HasProperty("_OcclusionMap") ? mat.GetTexture("_OcclusionMap") : null;
                    if (bm == null || nm == null || ms == null || ao == null) allPbrMapsBound = false;
                    if (bm != null) baseMaps.Add(bm);
                }

                int vertCount = merged != null ? merged.vertexCount : -1;
                int subMeshCount = merged != null ? merged.subMeshCount : -1;
                Vector2[] uv2 = merged != null ? merged.uv2 : null;
                bool uv2LenOk = merged != null && uv2 != null && uv2.Length == vertCount && vertCount >= 27174;
                bool uv2RangeOk = uv2LenOk;
                int uniqueControlIds = 0;
                if (uv2LenOk)
                {
                    var seenIds = new bool[27174];
                    for (int i = 0; i < uv2.Length; i++)
                    {
                        float vy = uv2[i].y;
                        int vid = Mathf.FloorToInt(uv2[i].x);
                        if (Mathf.Abs(vy - 1f) > 1e-4f || vid < 0 || vid >= 27174)
                        {
                            uv2RangeOk = false;
                            break;
                        }
                        if (!seenIds[vid])
                        {
                            seenIds[vid] = true;
                            uniqueControlIds++;
                        }
                    }
                }
                Expect(merged != null && subMeshCount == LeggedVatDriver.ExpectedSubMeshCount && uv2LenOk && uv2RangeOk && uniqueControlIds == 27174,
                    $"六足 VAT 合并网格 4-Submesh + UV2 索引：{LeggedVatDriver.MergedMeshAssetPath} subMeshes={subMeshCount}/4、拆点顶点={vertCount}（≥27174）、唯一控制点={uniqueControlIds}/27174");
                Expect(allMatsPresent && allMatsInstanced && allOffsetsZero && allPbrMapsBound && baseMaps.Count == LeggedVatDriver.ExpectedSubMeshCount,
                    $"六足 VAT 4 份共享 PBR 材质（机身/上腿/下腿/脚掌各自独立贴图）：present={allMatsPresent}, instancing={allMatsInstanced}, offset0={allOffsetsZero}, pbr4Ch={allPbrMapsBound}, distinctBaseMaps={baseMaps.Count}/4");

                int okCount = 0;
                bool anyClone = false;
                if (merged != null && allMatsPresent)
                {
                    for (int i = 0; i < 100; i++)
                    {
                        var go = new GameObject($"vat_test_{i:D3}");
                        cleanup.Add(go);
                        var mf = go.AddComponent<MeshFilter>();
                        var mr = go.AddComponent<MeshRenderer>();
                        float phase = (i * 0.137f) % 1f;
                        float speed = i % 5 == 0 ? 0f : 1f;
                        if (LeggedVatDriver.TryApplyMergedVatSetup(mf, mr, merged, vatMats, phase, speed))
                        {
                            okCount++;
                        }
                        Material[] assigned = mr.sharedMaterials;
                        if (assigned == null || assigned.Length != vatMats.Length)
                        {
                            anyClone = true;
                        }
                        else
                        {
                            for (int s = 0; s < vatMats.Length; s++)
                            {
                                if (!ReferenceEquals(assigned[s], vatMats[s]) || assigned[s].name.Contains("(Instance)"))
                                {
                                    anyClone = true;
                                }
                            }
                        }
                    }
                }
                Expect(okCount == 100 && !anyClone,
                    $"六足 VAT 100 台 4-Material 错峰 MPB 写入：成功 {okCount}/100，克隆材质={anyClone}（严禁克隆）");

                // 3e. 正式 3D Prefab 驱动真机验证（轮式 + 掘进 + 全部 9 台正式履带车 + 3 处运行时断链回归）
                GameObject wheeledPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehicleDynamicsLabRig.WheeledPrefabPath);
                GameObject burrowPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehicleDynamicsLabRig.BurrowPrefabPath);
                if (wheeledPrefab != null)
                {
                    GameObject wInst = Object.Instantiate(wheeledPrefab);
                    cleanup.Add(wInst);
                    var fwd = new WheeledLocomotionDriver();
                    fwd.Bind(wInst.transform);
                    fwd.Update(0.1f, new VehicleRigSignals { MoveSpeed = 3f, SteerAngle = 20f });
                    Expect(fwd.WheelCount == 4 && fwd.FrontWheelCount == 2,
                        $"正式轮式 Prefab mch_player_wheeled_base 轮节点绑定：wheels={fwd.WheelCount}, front={fwd.FrontWheelCount}");
                }
                if (burrowPrefab != null)
                {
                    GameObject bInst = Object.Instantiate(burrowPrefab);
                    cleanup.Add(bInst);
                    var fhd = new HoverBurrowLocomotionDriver();
                    fhd.Bind(bInst.transform, null, false);
                    fhd.Update(0.1f, new VehicleRigSignals { MoveSpeed = 2f });
                    Expect(fhd.SpinnerCount >= 1 && fhd.CurrentSpinAngleDeg > 10f,
                        $"正式掘进 Prefab mch_player_burrow_base 钻头关节绑定：spinners={fhd.SpinnerCount}, spinDeg={fhd.CurrentSpinAngleDeg:F1}°");
                }

                CheckAllNineFormalTrackedPrefabs(cleanup);
                CheckRuntimeTrackedBridgeRegressions(cleanup);
            }
            finally
            {
                foreach (GameObject g in cleanup)
                {
                    if (g != null) Object.DestroyImmediate(g);
                }
            }
        }

        private static void CheckAllNineFormalTrackedPrefabs(List<GameObject> cleanup)
        {
            var mpbCheck = new MaterialPropertyBlock();
            string[] texProps = { "_BaseMap", "_BumpMap", "_MetallicGlossMap", "_OcclusionMap" };
            int passedModels = 0;
            var failures = new List<string>();

            for (int p = 0; p < AllTrackedPrefabPaths.Length; p++)
            {
                string path = AllTrackedPrefabPaths[p];
                string modelName = Path.GetFileNameWithoutExtension(path);
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null)
                {
                    failures.Add($"{modelName}:Prefab缺失");
                    continue;
                }

                GameObject inst = Object.Instantiate(prefab);
                cleanup.Add(inst);

                var beltRenderers = new List<Renderer>(4);
                var beltOriginalMats = new List<Material[]>(4);
                var wheelNodes = new List<Transform>(12);
                var wheelRestRots = new List<Quaternion>(12);

                bool shaderOk = true;
                bool instancingOk = true;
                bool repeatWrapOk = true;
                bool splineOk = true;

                Transform[] all = inst.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if (t == null || t == inst.transform) continue;
                    string lower = t.name.ToLowerInvariant();
                    if (lower.StartsWith("skt_", StringComparison.Ordinal)) continue;

                    Renderer mr = t.GetComponent<Renderer>();
                    if (mr != null && lower.Contains("p_track_belt"))
                    {
                        beltRenderers.Add(mr);
                        Material[] origMats = mr.sharedMaterials;
                        var copy = new Material[origMats.Length];
                        Array.Copy(origMats, copy, origMats.Length);
                        beltOriginalMats.Add(copy);

                        MeshFilter beltMf = t.GetComponent<MeshFilter>();
                        Mesh beltMesh = beltMf != null ? beltMf.sharedMesh : null;

                        for (int m = 0; m < origMats.Length; m++)
                        {
                            Material mat = origMats[m];
                            if (mat == null || mat.shader == null || mat.shader.name != PresentationMaterials.TrackScrollShader)
                            {
                                shaderOk = false;
                            }
                            if (mat == null || !mat.enableInstancing)
                            {
                                instancingOk = false;
                            }
                            if (mat != null)
                            {
                                for (int tp = 0; tp < texProps.Length; tp++)
                                {
                                    if (!mat.HasProperty(texProps[tp])) continue;
                                    Texture tex = mat.GetTexture(texProps[tp]);
                                    if (tex != null && tex.wrapMode != TextureWrapMode.Repeat)
                                    {
                                        repeatWrapOk = false;
                                    }
                                }

                                // 若启用 Mode 1（3D 刚体履带块 GPU 样条循环），硬验闭环参数、TileLen 与 UV1/UV2 通道
                                if (mat.HasProperty("_TrackMotionMode") && mat.GetFloat("_TrackMotionMode") >= 0.5f)
                                {
                                    Vector4 s1 = mat.GetVector("_TrackLoopS1");
                                    Vector4 c0 = mat.GetVector("_TrackLoopC0");
                                    Vector4 c1 = mat.GetVector("_TrackLoopC1");
                                    Vector4 c2 = mat.GetVector("_TrackLoopC2");
                                    Vector4 c3 = mat.GetVector("_TrackLoopC3");
                                    float tileLen = mat.GetFloat(PresentationMaterials.TrackTileLengthPropId);
                                    bool radiiOk = c0.z > 0.02f && c1.z > 0.02f && c2.z > 0.02f && c3.z > 0.02f;
                                    bool uvOk = beltMesh != null
                                                && beltMesh.uv2 != null && beltMesh.uv2.Length == beltMesh.vertexCount
                                                && beltMesh.uv3 != null && beltMesh.uv3.Length == beltMesh.vertexCount;
                                    if (s1.w <= 0.5f || tileLen < 0.25f || !radiiOk || !uvOk)
                                    {
                                        splineOk = false;
                                    }
                                }
                            }
                        }
                    }
                    else if (!lower.Contains("fender") && !lower.Contains("frame") && !lower.Contains("belt")
                             && (lower.Contains("sprocket") || lower.Contains("idler") || lower.Contains("wheel") || lower.Contains("roller")))
                    {
                        wheelNodes.Add(t);
                        wheelRestRots.Add(t.localRotation);
                    }
                }

                var driver = new TrackedLocomotionDriver();
                driver.Bind(inst.transform);
                // dt=0.10s、MoveSpeed=2.0、TurnRate=45°/s：左滚≈0.678、右滚≈0.433，均落在 (0, 1) 内不回绕
                driver.Update(0.10f, new VehicleRigSignals { MoveSpeed = 2.0f, TurnRate = 45f });

                bool beltsScrolled = beltRenderers.Count >= 2;
                bool zeroClone = true;
                float maxLeftScroll = -1f;
                float maxRightScroll = -1f;
                for (int b = 0; b < beltRenderers.Count; b++)
                {
                    Renderer r = beltRenderers[b];
                    r.GetPropertyBlock(mpbCheck);
                    float sc = mpbCheck.GetFloat(PresentationMaterials.TrackScrollPropId);
                    if (sc <= 1e-4f) beltsScrolled = false;
                    string bn = r.name.ToLowerInvariant();
                    if (bn.EndsWith("_l", StringComparison.Ordinal) || bn.EndsWith("_fl", StringComparison.Ordinal) || bn.EndsWith("_rl", StringComparison.Ordinal))
                    {
                        maxLeftScroll = Mathf.Max(maxLeftScroll, sc);
                    }
                    else
                    {
                        maxRightScroll = Mathf.Max(maxRightScroll, sc);
                    }

                    Material[] afterMats = r.sharedMaterials;
                    Material[] beforeMats = beltOriginalMats[b];
                    if (afterMats.Length != beforeMats.Length) zeroClone = false;
                    for (int m = 0; m < Math.Min(afterMats.Length, beforeMats.Length); m++)
                    {
                        if (!ReferenceEquals(afterMats[m], beforeMats[m]) || (afterMats[m] != null && afterMats[m].name.Contains("(Instance)")))
                        {
                            zeroClone = false;
                        }
                    }
                }

                bool diffScrollOk = maxLeftScroll > maxRightScroll && maxRightScroll > 0f;
                int rotatedWheels = 0;
                for (int w = 0; w < wheelNodes.Count; w++)
                {
                    if (QuaternionMaxCompDiff(wheelNodes[w].localRotation, wheelRestRots[w]) > 1e-3f)
                    {
                        rotatedWheels++;
                    }
                }

                driver.Reset();
                bool resetZeroOk = true;
                for (int b = 0; b < beltRenderers.Count; b++)
                {
                    beltRenderers[b].GetPropertyBlock(mpbCheck);
                    if (Mathf.Abs(mpbCheck.GetFloat(PresentationMaterials.TrackScrollPropId)) > 1e-5f)
                    {
                        resetZeroOk = false;
                    }
                }

                bool modelOk = driver.BeltCount >= 2 && driver.RollerCount >= 8
                               && shaderOk && instancingOk && repeatWrapOk && splineOk
                               && beltsScrolled && diffScrollOk && rotatedWheels >= 8
                               && zeroClone && resetZeroOk;
                if (modelOk)
                {
                    passedModels++;
                }
                else
                {
                    failures.Add($"{modelName}(belts={driver.BeltCount},rollers={driver.RollerCount},rotWheels={rotatedWheels},sh={shaderOk},inst={instancingOk},rep={repeatWrapOk},spl={splineOk},sc={beltsScrolled},diff={diffScrollOk},noClone={zeroClone},rst={resetZeroOk})");
                }
            }

            Expect(passedModels == AllTrackedPrefabPaths.Length,
                $"全 9 台正式履带 Prefab（Belt>=2、Roller>=8、UrpTrackScrollLit+Instancing+Repeat、差速滚动+轮转、零克隆、Reset归零）：{passedModels}/{AllTrackedPrefabPaths.Length}" +
                (failures.Count > 0 ? "；失败=" + string.Join("；", failures) : string.Empty));
        }

        private static void CheckRuntimeTrackedBridgeRegressions(List<GameObject> cleanup)
        {
            var rigMod = new VehicleRigModule();
            var locoMod = new LocomotionDriverModule();
            var editorSource = new EditorArtAssetSource();
            bool prevHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool prevRig = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehRigId);
            bool prevGround = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId);
            bool prevArt = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);

            try
            {
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

                VehicleRigSystem.Clear();
                ArtViewFactory.ClearAll();
                ArtViewFactory.SetAssetSource(editorSource);
                VehicleRigAdapter.Install();
                FormalArtRuntimeBridge.Install();
                PresentationHost.Register(rigMod);
                PresentationHost.Register(locoMod);

                // 回归 1：缓存命中时先 DressMachine（同步触发 OnArtDressed）、后 AttachView → RebindKey 切至 LogicId 后可正常读到 VehicleRigSignals 滚动履带
                const int testLogicId = 987654;
                var playerGo = new GameObject("Regression_PlayerTracked");
                cleanup.Add(playerGo);
                var sil = new GameObject(PlaceholderSilhouette.PartsName);
                sil.transform.SetParent(playerGo.transform, false);

                ArtInstanceHandle playerHandle = ArtViewFactory.DressAsync(
                    playerGo, "machine", "chassis_track", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                bool initiallyBoundByInstanceId = playerHandle != null && locoMod.ContainsKey(playerGo.GetInstanceID());

                MachineView view = playerGo.AddComponent<MachineView>();
                var marker = new HomeValleyMachineMarker(testLogicId, "chassis_track", null, -1);
                marker.AttachView(view);

                TrackedLocomotionDriver playerDriver = null;
                bool reboundToLogicId = locoMod.ContainsKey(testLogicId) && !locoMod.ContainsKey(playerGo.GetInstanceID())
                                        && locoMod.TryGetTrackedDriver(testLogicId, out playerDriver);
                double t = 50.0;
                for (int f = 0; f < 8; f++)
                {
                    double z = f * 0.05;
                    double prevZ = Math.Max(0.0, z - 0.05);
                    VehicleRigSystem.SetSyntheticInput(testLogicId, new double2(0.0, prevZ), new double2(0.0, z), new float2(0f, 1f), false);
                    t += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, f + 1, 0f, false, true, "reg_track", null, 1f, 1f, t));
                }
                bool playerTrackMoved = reboundToLogicId && playerDriver != null && playerDriver.BeltCount >= 2 && playerDriver.LeftBeltScroll > 0f && playerDriver.LeftSpeed > 0.5f;
                Expect(initiallyBoundByInstanceId && playerTrackMoved,
                    $"缓存命中先 DressMachine 后 AttachView 断链回归：先挂 InstanceID={initiallyBoundByInstanceId}、RebindKey({testLogicId})={reboundToLogicId}、带面滚动={playerDriver?.LeftBeltScroll:F3}、线速={playerDriver?.LeftSpeed:F2}m/s");

                marker.DetachView();
                ArtViewFactory.Undress(playerGo);

                // 回归 2：敌方无 \"track\" 命名的履带单位（enemy_armorbot -> enm_foundry_armor_machine_base）按节点结构自动注册并经 Transform 差分估算器滚动与转向差速
                var enemyGo = new GameObject("Regression_EnemyArmorBot");
                cleanup.Add(enemyGo);
                ArtInstanceHandle enemyHandle = ArtViewFactory.DressAsync(
                    enemyGo, "enemy", "enemy_armorbot", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                int enemyKey = enemyGo.GetInstanceID();
                TrackedLocomotionDriver enemyDriver = null;
                bool enemyRegistered = enemyHandle != null
                                       && locoMod.TryGetTrackedDriver(enemyKey, out enemyDriver)
                                       && enemyDriver.BeltCount >= 2 && enemyDriver.RollerCount >= 8;
                // 前进 + 顺时针右转（1 初始化帧 + 6 推进帧，验证 Transform 差分速度与左右差速且不回绕 1.0）
                for (int f = 0; f < 7; f++)
                {
                    float yawDeg = f * 2.0f;
                    enemyGo.transform.rotation = Quaternion.Euler(0f, yawDeg, 0f);
                    enemyGo.transform.position += enemyGo.transform.forward * (2.4f * FixedDt);
                    locoMod.UpdateAll(FixedDt);
                }
                bool enemyMovedAndDiff = enemyRegistered && enemyDriver.LeftSpeed > enemyDriver.RightSpeed && enemyDriver.RightSpeed > 0.5f && enemyDriver.LeftBeltScroll > enemyDriver.RightBeltScroll;

                // 瞬移跳变保护：单帧平移 100m 不炸速度
                enemyGo.transform.position += new Vector3(100f, 0f, 0f);
                locoMod.UpdateAll(FixedDt);
                bool teleportFiltered = enemyRegistered && Mathf.Abs(enemyDriver.LeftSpeed) < 0.01f;

                Expect(enemyMovedAndDiff && teleportFiltered,
                    $"敌方无 \"track\" 命名自动注册 + Transform 差分速度回归（enemy_armorbot）：注册={enemyRegistered}、差速 左={enemyDriver?.LeftSpeed:F2} > 右={enemyDriver?.RightSpeed:F2}、滚动 左={enemyDriver?.LeftBeltScroll:F3} > 右={enemyDriver?.RightBeltScroll:F3}、瞬移过滤={teleportFiltered}");

                ArtViewFactory.Undress(enemyGo);

                // 回归 3：掘进车复合行走（履带 + 前钻头并行驱动）
                var burrowGo = new GameObject("Regression_BurrowComposite");
                cleanup.Add(burrowGo);
                ArtInstanceHandle burrowHandle = ArtViewFactory.DressAsync(
                    burrowGo, "machine", "chassis_burrow", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                int burrowKey = burrowGo.GetInstanceID();
                TrackedLocomotionDriver burrowTd = null;
                HoverBurrowLocomotionDriver burrowHd = null;
                bool burrowBothBound = burrowHandle != null
                                       && locoMod.TryGetTrackedDriver(burrowKey, out burrowTd)
                                       && locoMod.TryGetHoverBurrowDriver(burrowKey, out burrowHd)
                                       && burrowTd.BeltCount >= 2 && burrowHd.SpinnerCount >= 1;
                locoMod.SetSyntheticSignals(burrowKey, new VehicleRigSignals { MoveSpeed = 2.0f, TurnRate = 0f });
                locoMod.UpdateAll(0.15f);
                bool burrowBothMoved = burrowBothBound && burrowTd.LeftBeltScroll > 0f && burrowHd.CurrentSpinAngleDeg > 10f;
                Expect(burrowBothMoved,
                    $"掘进车复合行走（履带+钻头并行）：绑定={burrowBothBound}、履带滚动={burrowTd?.LeftBeltScroll:F3}、钻头自旋={burrowHd?.CurrentSpinAngleDeg:F1}°");

                ArtViewFactory.Undress(burrowGo);
            }
            finally
            {
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
                FormalArtRuntimeBridge.Uninstall();
                PresentationHost.Unregister(locoMod);
                PresentationHost.Unregister(rigMod);
                VehicleRigSystem.Clear();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, prevHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, prevRig);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, prevGround);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, prevArt);
            }
        }

        // ── 4. 120 台同屏 Burst CPU 耗时与零 GC ──

        private static void CheckPerfAndZeroAlloc120()
        {
            const int count = 120;
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
            VehicleGroundSystem.Clear();
            var groundMod = new VehicleGroundModule();
            groundMod.SetActiveSampler(MicroReliefSurfaceSampler.CreateCompositeLab());
            var roots = new List<GameObject>(count);
            try
            {
                PresentationHost.Register(groundMod);
                for (int i = 0; i < count; i++)
                {
                    var root = new GameObject($"perf_veh_{i}");
                    roots.Add(root);
                    var body = new GameObject("p_hull").transform;
                    body.SetParent(root.transform, false);
                    float x = -18f + (i % 12) * 3.2f;
                    float z = 1f + (i / 12) * 1.5f;
                    root.transform.position = new Vector3(x, 0f, z);
                    VehicleGroundSystem.Register(3000 + i, root, 0.8f, 0.55f, (VehicleArchetype)(i % 3), body, root.transform);
                }

                double t = 30.0;
                void RunBatch(int frames)
                {
                    for (int f = 0; f < frames; f++)
                    {
                        t += FixedDt;
                        PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, t, f + 1, 0f, false, true, "perf", null, 1f, 1f, t));
                    }
                }

                bool zeroGc = MeasureZeroAlloc(() => RunBatch(60), out string gcDetail);
                Expect(zeroGc && groundMod.LastJobCount == count,
                    $"120 台同屏贴地悬挂 60 帧零 GC（LastJobCount={groundMod.LastJobCount}）：{gcDetail}");

                const int sampleFrames = 240;
                var samples = new List<double>(sampleFrames);
                var sw = new Stopwatch();
                for (int f = 0; f < sampleFrames; f++)
                {
                    t += FixedDt;
                    var frame = new PresentationFrame(FixedDt, FixedDt, t, 100 + f, 0f, false, true, "perf", null, 1f, 1f, t);
                    sw.Restart();
                    groundMod.Tick(frame);
                    sw.Stop();
                    samples.Add(sw.Elapsed.TotalMilliseconds);
                }
                samples.Sort();
                double p50 = samples[samples.Count / 2];
                double p95 = samples[(int)(samples.Count * 0.95)];
                if (p50 <= 0.1)
                {
                    Expect(true, $"120 台 Burst CPU 耗时达标：p50={p50:F3} ms（≤ 0.100 ms）、p95={p95:F3} ms");
                }
                else
                {
                    Line($"  ⚠ 120 台 Burst CPU 耗时略高于目标：p50={p50:F3} ms（目标 ≤ 0.100 ms）、p95={p95:F3} ms（按规矩仅记警告不砍功能）");
                }
            }
            finally
            {
                PresentationHost.Unregister(groundMod);
                VehicleGroundSystem.Clear();
                PresentationFeatureRegistry.ResetToDefaults();
                foreach (GameObject g in roots)
                {
                    if (g != null) Object.DestroyImmediate(g);
                }
            }
        }

        // ── 5. pl.vehground 开/关 sim 哈希逐位相等 ──

        private static void CheckSimHashOnOff()
        {
            var groundMod = new VehicleGroundModule();
            var locoMod = new LocomotionDriverModule();
            bool ok = PresentationSimHash.CheckOnOff(out string detail, groundMod, locoMod);
            Expect(ok, "开关 sim 哈希一致（pl.vehground：VehicleGroundModule + LocomotionDriverModule）：" + detail);
        }

        // ── 6. 大起伏四地形 × 6 种正式底盘（24 台）实景沙盒验证 ──

        private static void CheckBigReliefMultiChassisLab()
        {
            GameObject host = new GameObject("VehicleDynamicsLabValidateHost");
            VehicleDynamicsLabRig rig = host.AddComponent<VehicleDynamicsLabRig>();
            try
            {
                rig.Build();
                rig.Paused = false;
                rig.SlowMotion = 1f;

                IReadOnlyList<DemoChassisInfo> summary = rig.DemoChassisSummary;
                bool[] seenTerrainChassis = new bool[VehicleDynamicsLabRig.LabTerrainCount * VehicleDynamicsLabRig.DemoChassisTypeCount];
                int formalCount = 0;
                int leggedCount = 0;
                int leggedIkCount = 0;
                for (int i = 0; i < summary.Count; i++)
                {
                    DemoChassisInfo info = summary[i];
                    if (info.UsingFormalAsset) formalCount++;
                    if (info.TerrainIndex >= 0 && info.TerrainIndex < VehicleDynamicsLabRig.LabTerrainCount &&
                        info.ChassisIndex >= 0 && info.ChassisIndex < VehicleDynamicsLabRig.DemoChassisTypeCount)
                    {
                        seenTerrainChassis[info.TerrainIndex * VehicleDynamicsLabRig.DemoChassisTypeCount + info.ChassisIndex] = true;
                    }
                    if (info.ChassisId == "mch_player_legged_base")
                    {
                        leggedCount++;
                        if (info.UsingIk && !info.UsingSharedVatMaterials) leggedIkCount++;
                    }
                }

                int distinctPairs = 0;
                for (int i = 0; i < seenTerrainChassis.Length; i++)
                {
                    if (seenTerrainChassis[i]) distinctPairs++;
                }

                bool layoutOk = rig.TerrainCount == 4 &&
                                rig.LaneDemoVehicleCount == 24 &&
                                distinctPairs == 24 &&
                                formalCount == 24 &&
                                rig.LaneDemosUsingFormalAssets &&
                                rig.VatUsingMergedAsset &&
                                rig.VatAllInstancesShareMaterials &&
                                leggedCount == 4 &&
                                leggedIkCount == 4 &&
                                rig.LaneLeggedUsingIk &&
                                rig.VatUnitCount == VehicleDynamicsLabRig.VatUnitTargetCount;
                Expect(layoutOk,
                    $"大起伏实验室编制（4地形×6底盘=24台正式资产；跑道六足走实战 IK 锁脚、Vat100 军团 VAT 共享零克隆）：terrains={rig.TerrainCount}/4, vehicles={rig.LaneDemoVehicleCount}/24, distinctPairs={distinctPairs}/24, formal={formalCount}/24, laneFormal={rig.LaneDemosUsingFormalAssets}, laneLeggedIk={rig.LaneLeggedUsingIk} ({leggedIkCount}/{leggedCount}), vat100={rig.VatUnitCount}/{VehicleDynamicsLabRig.VatUnitTargetCount}, vatMerged={rig.VatUsingMergedAsset}, vatShared={rig.VatAllInstancesShareMaterials}");

                float minClearance = float.MaxValue;
                float[] minY = { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
                float[] maxY = { float.MinValue, float.MinValue, float.MinValue, float.MinValue };
                float[] maxAbsPitch = new float[4];
                float[] maxAbsRoll = new float[4];

                void SampleCurrentFrame()
                {
                    IReadOnlyList<DemoChassisInfo> cur = rig.DemoChassisSummary;
                    for (int i = 0; i < cur.Count; i++)
                    {
                        DemoChassisInfo info = cur[i];
                        int ti = info.TerrainIndex;
                        if (ti < 0 || ti >= 4) continue;
                        if (info.UnderbodyClearance < minClearance) minClearance = info.UnderbodyClearance;
                        if (info.GroundY < minY[ti]) minY[ti] = info.GroundY;
                        if (info.GroundY > maxY[ti]) maxY[ti] = info.GroundY;
                        float ap = Mathf.Abs(info.GroundPitchDeg);
                        float ar = Mathf.Abs(info.GroundRollDeg);
                        if (ap > maxAbsPitch[ti]) maxAbsPitch[ti] = ap;
                        if (ar > maxAbsRoll[ti]) maxAbsRoll[ti] = ar;
                    }
                }

                SampleCurrentFrame();
                for (int f = 0; f < 180; f++)
                {
                    rig.StepSimulation(FixedDt);
                    SampleCurrentFrame();
                }

                float span0 = maxY[0] - minY[0];
                float span1 = maxY[1] - minY[1];
                float span2 = maxY[2] - minY[2];
                float span3 = maxY[3] - minY[3];

                Expect(minClearance >= -0.025f,
                    $"大起伏实验室 180 帧最小车底净空：{minClearance:F4} m（≥ -0.025 m）");
                Expect(maxAbsPitch[0] >= 15f && maxAbsPitch[2] >= 15f && maxAbsRoll[3] >= 12f,
                    $"大起伏姿态响应峰值：陡坡|P|={maxAbsPitch[0]:F2}°（≥15°）、大波浪|P|={maxAbsPitch[2]:F2}°（≥15°）、交叉侧倾|R|={maxAbsRoll[3]:F2}°（≥12°）；阶梯|P|={maxAbsPitch[1]:F2}°、交叉|P|={maxAbsPitch[3]:F2}°");
                Expect(span0 >= 2.8f && span1 >= 1.1f && span2 >= 1.1f && span3 >= 1.1f,
                    $"4 块地形车辆高度极差：陡坡={span0:F3}m（≥2.8m）、大阶梯={span1:F3}m（≥1.1m）、大波浪={span2:F3}m（≥1.1m）、交叉侧倾={span3:F3}m（≥1.1m）");

                // 核实 Stress120 压测区与 Vat100 展区采样高度全为 0（零串扰）
                MicroReliefSurfaceSampler sampler = MicroReliefSurfaceSampler.CreateCompositeLab();
                float maxStressAbsH = 0f;
                float maxVatAbsH = 0f;
                const int probeGrid = 20;
                for (int ix = 0; ix <= probeGrid; ix++)
                {
                    float tx = (float)ix / probeGrid;
                    float sx = Mathf.Lerp(VehicleDynamicsLabRig.StressPadCenterX - VehicleDynamicsLabRig.StressPadSizeX * 0.5f,
                        VehicleDynamicsLabRig.StressPadCenterX + VehicleDynamicsLabRig.StressPadSizeX * 0.5f, tx);
                    float vx = Mathf.Lerp(VehicleDynamicsLabRig.VatPadCenterX - VehicleDynamicsLabRig.VatPadSizeX * 0.5f,
                        VehicleDynamicsLabRig.VatPadCenterX + VehicleDynamicsLabRig.VatPadSizeX * 0.5f, tx);
                    for (int iz = 0; iz <= probeGrid; iz++)
                    {
                        float tz = (float)iz / probeGrid;
                        float sz = Mathf.Lerp(VehicleDynamicsLabRig.StressPadCenterZ - VehicleDynamicsLabRig.StressPadSizeZ * 0.5f,
                            VehicleDynamicsLabRig.StressPadCenterZ + VehicleDynamicsLabRig.StressPadSizeZ * 0.5f, tz);
                        float vz = Mathf.Lerp(VehicleDynamicsLabRig.VatPadCenterZ - VehicleDynamicsLabRig.VatPadSizeZ * 0.5f,
                            VehicleDynamicsLabRig.VatPadCenterZ + VehicleDynamicsLabRig.VatPadSizeZ * 0.5f, tz);

                        sampler.SampleSurface(new float2(sx, sz), out float sh, out float3 sn);
                        sampler.SampleSurface(new float2(vx, vz), out float vh, out float3 vn);
                        maxStressAbsH = Mathf.Max(maxStressAbsH, Mathf.Abs(sh), Mathf.Abs(sn.x), Mathf.Abs(sn.z));
                        maxVatAbsH = Mathf.Max(maxVatAbsH, Mathf.Abs(vh), Mathf.Abs(vn.x), Mathf.Abs(vn.z));
                    }
                }
                Expect(maxStressAbsH <= 1e-6f && maxVatAbsH <= 1e-6f,
                    $"Stress120 与 Vat100 展区零串扰：Stress max(|h|,|nx|,|nz|)={maxStressAbsH:E2}、VAT max(|h|,|nx|,|nz|)={maxVatAbsH:E2}（均 ≤ 1e-6）");
            }
            finally
            {
                rig.Clear();
                if (host != null) Object.DestroyImmediate(host);
            }
        }

        // ── 7. 独立底盘悬挂柔顺形变与微地形障碍解耦验证（轮式/履带/巨像/悬浮/六足 VAT/大起伏180帧/零GC） ──

        private static void CheckChassisDeformationAndObstacles()
        {
            var prevHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            var prevGround = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
            VehicleGroundSystem.Clear();
            var groundMod = new VehicleGroundModule();
            var cleanup = new List<GameObject>(8);
            var disposables = new List<ChassisDeformationRig>(8);
            var mpbCheck = new MaterialPropertyBlock();

            try
            {
                PresentationHost.Register(groundMod);
                double simT = 100.0;
                Quaternion forwardToPlusZ = Quaternion.Euler(0f, -90f, 0f);

                // 7a. 轮式单轮压小石头 (+0.095m) 与小沟 (-0.095m) 车身解耦 + 挡泥板同步随动 + Reset 归零
                GameObject wheeledPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehicleDynamicsLabRig.WheeledPrefabPath);
                Expect(wheeledPrefab != null, "底盘形变测试：正式轮式 Prefab 加载成功");
                if (wheeledPrefab != null)
                {
                    var wRoot = new GameObject("deform_wheeled_root");
                    cleanup.Add(wRoot);
                    var wPivot = new GameObject("BodyPivot").transform;
                    wPivot.SetParent(wRoot.transform, false);
                    GameObject wModel = Object.Instantiate(wheeledPrefab, wPivot, false);
                    wModel.transform.localPosition = Vector3.zero;
                    wModel.transform.localRotation = forwardToPlusZ;
                    wModel.transform.localScale = Vector3.one;

                    Transform wheelFL = FindDeepByName(wModel.transform, "p_wheel_fl");
                    Transform fenderFL = FindDeepByName(wModel.transform, "p_fender_fl");
                    Vector3 wheelFLRest = wheelFL != null ? wheelFL.localPosition : Vector3.zero;
                    Vector3 fenderFLRest = fenderFL != null ? fenderFL.localPosition : Vector3.zero;
                    float2 flXZ = wheelFL != null ? new float2(wheelFL.position.x, wheelFL.position.z) : float2.zero;

                    const int wKey = 7101;
                    VehicleGroundSystem.Register(wKey, null, 0.90f, 0.755f, VehicleArchetype.Wheel, wPivot, wRoot.transform);
                    VehicleGroundSystem.SetChassisCompliance(wKey, 0.155f, 0.160f, 0.110f);
                    var wRig = new ChassisDeformationRig();
                    disposables.Add(wRig);
                    wRig.Bind(wModel.transform, ChassisDeformKind.Wheeled, createWheeledAxleLinks: true, null, 0.90f, 0.755f);

                    // 检查彻底移除 _shock 白色棒子
                    bool hasShockRod = false;
                    Transform[] wChildren = wModel.GetComponentsInChildren<Transform>(true);
                    for (int ci = 0; ci < wChildren.Length; ci++)
                    {
                        if (wChildren[ci] != null && wChildren[ci].name.IndexOf("_shock", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            hasShockRod = true;
                            break;
                        }
                    }
                    Expect(!hasShockRod, $"轮式底盘已彻底移除 _shock 白色棒子：hasShockRod={hasShockRod}");

                    // 大石头 (+0.160m)
                    MicroReliefSurfaceSampler stoneSampler = MicroReliefSurfaceSampler.CreateObstacleTest(
                        stonePos: flXZ,
                        stoneRadii: new float2(0.46f, 0.40f),
                        stoneHeight: 0.160f,
                        ditchPos: new float2(99f, 99f),
                        ditchDepth: 0f);
                    groundMod.SetActiveSampler(stoneSampler);
                    for (int f = 0; f < 45; f++)
                    {
                        simT += FixedDt;
                        PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, f + 1, 0f, false, true, "def_w_stone", null, 1f, 1f, simT));
                        wRig.Update(FixedDt, in stoneSampler);
                    }
                    VehicleGroundSystem.TryGetGroundPose(wKey, out VehicleGroundPose stonePose);
                    ChassisDeformTelemetry stoneTel = wRig.Telemetry;
                    float wheelDeltaY = wheelFL != null ? wheelFL.localPosition.y - wheelFLRest.y : 0f;
                    float fenderDeltaY = fenderFL != null ? fenderFL.localPosition.y - fenderFLRest.y : 0f;
                    float fenderWheelDiff = Mathf.Abs(fenderDeltaY - wheelDeltaY);
                    bool stoneOk = wheelFL != null && fenderFL != null
                                   && wheelDeltaY >= 0.120f
                                   && stoneTel.MaxAxleAngleDeg >= 15f
                                   && Mathf.Abs(stonePose.GroundY) < 0.035f
                                   && fenderWheelDiff < 1e-3f;
                    Expect(stoneOk,
                        $"轮式单轮压大石头(+0.160m)解耦：轮压缩={wheelDeltaY:F4}m(≥0.120)、摆臂={stoneTel.MaxAxleAngleDeg:F2}°(≥15°)、车身抬升={stonePose.GroundY:F4}m(<0.035)、挡泥板-轮差={fenderWheelDiff:E2}m(<1e-3)");

                    // 深沟 (-0.155m)
                    wRig.Reset();
                    VehicleGroundSystem.Unregister(wKey);
                    wPivot.localPosition = Vector3.zero;
                    wPivot.localRotation = Quaternion.identity;
                    VehicleGroundSystem.Register(wKey, null, 0.90f, 0.755f, VehicleArchetype.Wheel, wPivot, wRoot.transform);
                    VehicleGroundSystem.SetChassisCompliance(wKey, 0.155f, 0.160f, 0.110f);

                    MicroReliefSurfaceSampler ditchSampler = MicroReliefSurfaceSampler.CreateObstacleTest(
                        stonePos: new float2(99f, 99f),
                        stoneHeight: 0f,
                        ditchPos: flXZ,
                        ditchRadii: new float2(0.46f, 0.40f),
                        ditchDepth: 0.155f);
                    groundMod.SetActiveSampler(ditchSampler);
                    for (int f = 0; f < 45; f++)
                    {
                        simT += FixedDt;
                        PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, 100 + f, 0f, false, true, "def_w_ditch", null, 1f, 1f, simT));
                        wRig.Update(FixedDt, in ditchSampler);
                    }
                    VehicleGroundSystem.TryGetGroundPose(wKey, out VehicleGroundPose ditchPose);
                    float ditchWheelDeltaY = wheelFL != null ? wheelFL.localPosition.y - wheelFLRest.y : 0f;
                    bool ditchOk = wheelFL != null
                                   && -ditchWheelDeltaY >= 0.110f
                                   && Mathf.Abs(ditchPose.GroundY) < 0.035f;
                    Expect(ditchOk,
                        $"轮式单轮压深沟(-0.155m)解耦：轮下探={-ditchWheelDeltaY:F4}m(≥0.110)、车身下沉={ditchPose.GroundY:F4}m(|·|<0.035)");

                    wRig.Reset();
                    float rstWheelErr = wheelFL != null ? Vector3.Distance(wheelFL.localPosition, wheelFLRest) : 1f;
                    float rstFenderErr = fenderFL != null ? Vector3.Distance(fenderFL.localPosition, fenderFLRest) : 1f;
                    Expect(rstWheelErr < 1e-4f && rstFenderErr < 1e-4f && wRig.Telemetry.MaxAxleAngleDeg < 1e-4f,
                        $"轮式 Reset() 归零：轮误差={rstWheelErr:E2}、挡泥板误差={rstFenderErr:E2}、摆臂角={wRig.Telemetry.MaxAxleAngleDeg:E2}°");

                    VehicleGroundSystem.Unregister(wKey);
                }

                // 7b. 履带 (mch_player_tracked_base) 与巨像 (mch_player_colossus_base) 过前石后沟 S 波浪形变 + 刚体摇臂 + 零克隆
                CheckSingleTrackedDeform("Tracked", VehicleDynamicsLabRig.TrackedPrefabPath, 7102, 0.975f, 0.761f, 0.085f, 0.085f, 0.070f, forwardToPlusZ, groundMod, mpbCheck, cleanup, disposables, ref simT);
                CheckSingleTrackedDeform("Colossus", VehicleDynamicsLabRig.ColossusPrefabPath, 7103, 1.398f, 1.095f, 0.095f, 0.095f, 0.075f, forwardToPlusZ, groundMod, mpbCheck, cleanup, disposables, ref simT);

                // 7c. 悬浮围裙与六足 VAT 接地形变 + 零克隆
                GameObject hoverPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehicleDynamicsLabRig.HoverPrefabPath);
                if (hoverPrefab != null)
                {
                    var hRoot = new GameObject("deform_hover_root");
                    cleanup.Add(hRoot);
                    var hPivot = new GameObject("BodyPivot").transform;
                    hPivot.SetParent(hRoot.transform, false);
                    GameObject hModel = Object.Instantiate(hoverPrefab, hPivot, false);
                    hModel.transform.localPosition = new Vector3(0f, 0.08f, 0f);
                    hModel.transform.localRotation = forwardToPlusZ;
                    Transform skirt = FindDeepByName(hModel.transform, "p_hover_skirt");
                    Vector3 skirtRestScale = skirt != null ? skirt.localScale : Vector3.one;
                    Vector3 skirtRestPos = skirt != null ? skirt.localPosition : Vector3.zero;
                    Quaternion skirtRestRot = skirt != null ? skirt.localRotation : Quaternion.identity;

                    const int hKey = 7104;
                    VehicleGroundSystem.Register(hKey, null, 1.575f, 1.24f, VehicleArchetype.Hover, hPivot, hRoot.transform);
                    VehicleGroundSystem.SetChassisCompliance(hKey, 0.140f, 0.110f, 0.100f);
                    var hRig = new ChassisDeformationRig();
                    disposables.Add(hRig);
                    hRig.Bind(hModel.transform, ChassisDeformKind.Hover, createWheeledAxleLinks: false, null, 1.575f, 1.24f);

                    Vector3 fwdProbe = hModel.transform.TransformPoint(new Vector3(1.575f * 0.72f, 0f, 0f));
                    MicroReliefSurfaceSampler hSampler = MicroReliefSurfaceSampler.CreateObstacleTest(
                        stonePos: new float2(fwdProbe.x, fwdProbe.z),
                        stoneRadii: new float2(0.55f, 0.55f),
                        stoneHeight: 0.14f,
                        ditchPos: new float2(99f, 99f),
                        ditchDepth: 0f);
                    groundMod.SetActiveSampler(hSampler);
                    for (int f = 0; f < 45; f++)
                    {
                        simT += FixedDt;
                        PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, 300 + f, 0f, false, true, "def_hover", null, 1f, 1f, simT));
                        hRig.Update(FixedDt, in hSampler);
                    }
                    float hoverComp = hRig.Telemetry.MaxCompressionMeters;
                    bool hoverActive = skirt != null
                                       && hoverComp > 0.01f
                                       && (Vector3.Distance(skirt.localScale, skirtRestScale) > 1e-3f
                                           || QuaternionMaxCompDiff(skirt.localRotation, skirtRestRot) > 1e-3f);
                    hRig.Reset();
                    bool hoverResetOk = skirt != null
                                        && Vector3.Distance(skirt.localScale, skirtRestScale) < 1e-4f
                                        && Vector3.Distance(skirt.localPosition, skirtRestPos) < 1e-4f;
                    Expect(hoverActive && hoverResetOk,
                        $"悬浮围裙压缩/倾转与 Reset：active={hoverActive}、comp={hoverComp:F4}、reset={hoverResetOk}");
                    VehicleGroundSystem.Unregister(hKey);
                }

                Mesh vatMerged = AssetDatabase.LoadAssetAtPath<Mesh>(VehicleDynamicsLabRig.VatMergedMeshAssetPath);
                var vatMats = new Material[VehicleDynamicsLabRig.VatMaterialAssetPaths.Length];
                bool allVatMats = true;
                for (int m = 0; m < vatMats.Length; m++)
                {
                    vatMats[m] = AssetDatabase.LoadAssetAtPath<Material>(VehicleDynamicsLabRig.VatMaterialAssetPaths[m]);
                    if (vatMats[m] == null) allVatMats = false;
                }
                if (vatMerged != null && allVatMats)
                {
                    var lRoot = new GameObject("deform_legged_root");
                    cleanup.Add(lRoot);
                    var lPivot = new GameObject("BodyPivot").transform;
                    lPivot.SetParent(lRoot.transform, false);
                    var lGo = new GameObject("mch_player_legged_vat");
                    lGo.transform.SetParent(lPivot, false);
                    lGo.transform.localRotation = forwardToPlusZ;
                    lGo.AddComponent<MeshFilter>().sharedMesh = vatMerged;
                    var lMr = lGo.AddComponent<MeshRenderer>();
                    lMr.sharedMaterials = vatMats;

                    const int lKey = 7105;
                    VehicleGroundSystem.Register(lKey, null, 1.395f, 1.64f, VehicleArchetype.Track, lPivot, lRoot.transform);
                    VehicleGroundSystem.SetChassisCompliance(lKey, 0.150f, 0.150f, 0.140f);
                    var lRig = new ChassisDeformationRig();
                    disposables.Add(lRig);
                    lRig.Bind(lGo.transform, ChassisDeformKind.LeggedVat, false, lMr, 1.395f, 1.64f);

                    Vector3 flFootWorld = lGo.transform.TransformPoint(new Vector3(1.395f * 0.72f, 0f, 1.64f * 0.72f));
                    MicroReliefSurfaceSampler lSampler = MicroReliefSurfaceSampler.CreateObstacleTest(
                        stonePos: new float2(flFootWorld.x, flFootWorld.z),
                        stoneRadii: new float2(0.55f, 0.55f),
                        stoneHeight: 0.10f,
                        ditchPos: new float2(99f, 99f),
                        ditchDepth: 0f);
                    groundMod.SetActiveSampler(lSampler);
                    for (int f = 0; f < 45; f++)
                    {
                        simT += FixedDt;
                        PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, 400 + f, 0f, false, true, "def_legged", null, 1f, 1f, simT));
                        lRig.Update(FixedDt, in lSampler);
                    }
                    lMr.GetPropertyBlock(mpbCheck);
                    Vector4 conform = mpbCheck.GetVector(PresentationMaterials.FootConformHeightsPropId);
                    float maxConform = Mathf.Max(Mathf.Max(Mathf.Abs(conform.x), Mathf.Abs(conform.y)), Mathf.Max(Mathf.Abs(conform.z), Mathf.Abs(conform.w)));
                    bool sharedOk = true;
                    Material[] afterMats = lMr.sharedMaterials;
                    if (afterMats == null || afterMats.Length != vatMats.Length) sharedOk = false;
                    else
                    {
                        for (int m = 0; m < vatMats.Length; m++)
                        {
                            if (!ReferenceEquals(afterMats[m], vatMats[m]) || afterMats[m].name.Contains("(Instance)")) sharedOk = false;
                        }
                    }
                    lRig.Reset();
                    lMr.GetPropertyBlock(mpbCheck);
                    Vector4 resetConform = mpbCheck.GetVector(PresentationMaterials.FootConformHeightsPropId);
                    bool resetZero = resetConform.sqrMagnitude < 1e-8f;
                    Expect(maxConform >= 0.04f && sharedOk && resetZero,
                        $"六足 VAT 接地形变 MPB 与零克隆：max|_FootConformHeights|={maxConform:F4}m(≥0.04)、4材质共享={sharedOk}、Reset归零={resetZero}");
                    VehicleGroundSystem.Unregister(lKey);
                }

                // 7d. 大起伏实验室 180 帧全底盘形变覆盖 + ChassisDeformationRig 连续 60 帧零 GC
                PresentationHost.Unregister(groundMod);
                VehicleGroundSystem.Clear();
                GameObject labHost = new GameObject("DeformLabValidateHost");
                cleanup.Add(labHost);
                VehicleDynamicsLabRig labRig = labHost.AddComponent<VehicleDynamicsLabRig>();
                try
                {
                    labRig.Build();
                    labRig.Paused = false;
                    labRig.SlowMotion = 1f;
                    float peakWComp = 0f, peakWExt = 0f, peakAxle = 0f, peakBelt = 0f;
                    for (int f = 0; f < 180; f++)
                    {
                        labRig.StepSimulation(FixedDt);
                        peakWComp = Mathf.Max(peakWComp, labRig.MaxDemoWheelCompression);
                        peakWExt = Mathf.Max(peakWExt, labRig.MaxDemoWheelExtension);
                        peakAxle = Mathf.Max(peakAxle, labRig.MaxDemoAxleAngleDeg);
                        peakBelt = Mathf.Max(peakBelt, labRig.MaxDemoTrackBeltDeform);
                    }
                    Expect(peakWComp >= 0.11f && peakWExt >= 0.10f && peakAxle >= 14f && peakBelt >= 0.075f,
                        $"大起伏实验室 180 帧大形变覆盖：轮压缩={peakWComp:F3}m(≥0.11)、轮下探={peakWExt:F3}m(≥0.10)、摆臂={peakAxle:F2}°(≥14°)、履带形变={peakBelt:F3}m(≥0.075)");
                }
                finally
                {
                    labRig.Clear();
                }

                // 连续 60 帧 ChassisDeformationRig.Update 严格零 GC 验证
                if (wheeledPrefab != null)
                {
                    var gcRoot = new GameObject("deform_gc_root");
                    cleanup.Add(gcRoot);
                    GameObject gcModel = Object.Instantiate(wheeledPrefab, gcRoot.transform, false);
                    gcModel.transform.localRotation = forwardToPlusZ;
                    var gcRig = new ChassisDeformationRig();
                    disposables.Add(gcRig);
                    gcRig.Bind(gcModel.transform, ChassisDeformKind.Wheeled, true, null, 0.90f, 0.755f);
                    MicroReliefSurfaceSampler gcSampler = MicroReliefSurfaceSampler.CreateCompositeLab();
                    gcRig.Update(FixedDt, in gcSampler); // warmup
                    bool zeroGc = MeasureZeroAlloc(() =>
                    {
                        for (int f = 0; f < 60; f++)
                        {
                            gcRig.Update(FixedDt, in gcSampler);
                        }
                    }, out string gcDetail);
                    Expect(zeroGc, $"ChassisDeformationRig 连续 60 帧 Update 严格零 GC：{gcDetail}");
                }
            }
            finally
            {
                for (int i = 0; i < disposables.Count; i++)
                {
                    disposables[i]?.Dispose();
                }
                PresentationHost.Unregister(groundMod);
                VehicleGroundSystem.Clear();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, prevHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, prevGround);
                for (int i = 0; i < cleanup.Count; i++)
                {
                    if (cleanup[i] != null) Object.DestroyImmediate(cleanup[i]);
                }
            }
        }

        private static void CheckSingleTrackedDeform(
            string label,
            string prefabPath,
            int key,
            float halfLength,
            float halfWidth,
            float jounce,
            float droop,
            float bellyClearance,
            Quaternion forwardToPlusZ,
            VehicleGroundModule groundMod,
            MaterialPropertyBlock mpbCheck,
            List<GameObject> cleanup,
            List<ChassisDeformationRig> disposables,
            ref double simT)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefab == null)
            {
                Expect(false, $"履带形变 {label} Prefab 加载失败：{prefabPath}");
                return;
            }

            var root = new GameObject($"deform_{label}_root");
            cleanup.Add(root);
            var pivot = new GameObject("BodyPivot").transform;
            pivot.SetParent(root.transform, false);
            GameObject model = Object.Instantiate(prefab, pivot, false);
            model.transform.localPosition = Vector3.zero;
            model.transform.localRotation = forwardToPlusZ;
            model.transform.localScale = Vector3.one;

            // 找到左侧负重轮、左侧履带带面、独立刚体摇臂 p_bogie_*，在前段轮放 +0.105m 大石、后段轮放 -0.100m 深沟构成安全净空 S 波浪组合障碍
            Transform frontWheel = null;
            Transform rearWheel = null;
            Renderer beltL = null;
            Material[] origMats = null;
            var bogieNodes = new List<Transform>(4);
            var bogieRestPos = new List<Vector3>(4);
            var bogieRestRot = new List<Quaternion>(4);
            var leftWheels = new List<Transform>(8);
            var wheelRestYs = new List<float>(8);
            Transform[] all = model.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null) continue;
                string lower = t.name.ToLowerInvariant();
                if (lower.Contains("p_track_belt_l"))
                {
                    beltL = t.GetComponent<Renderer>();
                    if (beltL != null)
                    {
                        Material[] sm = beltL.sharedMaterials;
                        origMats = new Material[sm.Length];
                        Array.Copy(sm, origMats, sm.Length);
                    }
                }
                else if (lower.StartsWith("p_bogie_", StringComparison.Ordinal))
                {
                    bogieNodes.Add(t);
                    bogieRestPos.Add(t.localPosition);
                    bogieRestRot.Add(t.localRotation);
                }
                else if (lower.StartsWith("p_wheel_", StringComparison.Ordinal) && lower.EndsWith("_l", StringComparison.Ordinal))
                {
                    leftWheels.Add(t);
                    wheelRestYs.Add(t.localPosition.y);
                }
            }
            if (leftWheels.Count >= 2)
            {
                leftWheels.Sort((a, b) => a.position.z.CompareTo(b.position.z));
                wheelRestYs.Clear();
                for (int i = 0; i < leftWheels.Count; i++) wheelRestYs.Add(leftWheels[i].localPosition.y);
                rearWheel = leftWheels[0];
                frontWheel = leftWheels[leftWheels.Count - 1];
            }

            float2 stonePos = frontWheel != null ? new float2(frontWheel.position.x, frontWheel.position.z) : float2.zero;
            float2 ditchPos = rearWheel != null ? new float2(rearWheel.position.x, rearWheel.position.z) : new float2(0f, -1f);
            MicroReliefSurfaceSampler sampler = MicroReliefSurfaceSampler.CreateObstacleTest(
                stonePos: stonePos,
                stoneRadii: new float2(0.46f, 0.40f),
                stoneHeight: 0.105f,
                ditchPos: ditchPos,
                ditchRadii: new float2(0.46f, 0.40f),
                ditchDepth: 0.100f);
            groundMod.SetActiveSampler(sampler);

            VehicleGroundSystem.Register(key, null, halfLength, halfWidth, VehicleArchetype.Track, pivot, root.transform);
            VehicleGroundSystem.SetChassisCompliance(key, jounce, droop, bellyClearance);
            var rig = new ChassisDeformationRig();
            disposables.Add(rig);
            rig.Bind(model.transform, ChassisDeformKind.Tracked, false, null, halfLength, halfWidth);

            for (int f = 0; f < 45; f++)
            {
                simT += FixedDt;
                PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, 200 + f, 0f, false, true, "def_trk", null, 1f, 1f, simT));
                rig.Update(FixedDt, in sampler);
            }

            float maxWheelDeltaY = 0f;
            for (int i = 0; i < leftWheels.Count; i++)
            {
                maxWheelDeltaY = Mathf.Max(maxWheelDeltaY, Mathf.Abs(leftWheels[i].localPosition.y - wheelRestYs[i]));
            }

            float maxUp = 0f;
            float maxDown = 0f;
            bool zeroClone = beltL != null && origMats != null;
            if (beltL != null)
            {
                beltL.GetPropertyBlock(mpbCheck);
                Vector4 defOff = mpbCheck.GetVector(PresentationMaterials.TrackDeformOffsetPropId);
                maxUp = Mathf.Max(0f, Mathf.Max(Mathf.Max(defOff.x, defOff.y), Mathf.Max(defOff.z, defOff.w)));
                maxDown = Mathf.Max(0f, Mathf.Max(Mathf.Max(-defOff.x, -defOff.y), Mathf.Max(-defOff.z, -defOff.w)));
                Material[] after = beltL.sharedMaterials;
                if (after == null || after.Length != origMats.Length) zeroClone = false;
                else
                {
                    for (int m = 0; m < origMats.Length; m++)
                    {
                        if (!ReferenceEquals(after[m], origMats[m]) || after[m].name.Contains("(Instance)")) zeroClone = false;
                    }
                }
            }

            bool isTrackedBase = string.Equals(label, "Tracked", StringComparison.OrdinalIgnoreCase);
            bool bogieMatsRigid = true;
            float maxBogieAngleDeg = 0f;
            for (int bi = 0; bi < bogieNodes.Count; bi++)
            {
                Renderer br = bogieNodes[bi].GetComponent<Renderer>();
                Material bm = br != null ? br.sharedMaterial : null;
                if (bm == null || bm.shader == null || bm.shader.name != "Universal Render Pipeline/Lit"
                    || bm.HasProperty(PresentationMaterials.TrackDeformOffsetPropId))
                {
                    bogieMatsRigid = false;
                }
                maxBogieAngleDeg = Mathf.Max(maxBogieAngleDeg, Quaternion.Angle(bogieNodes[bi].localRotation, bogieRestRot[bi]));
            }

            float waveSpan = maxUp + maxDown;
            rig.Reset();
            float resetBeltMag = 1f;
            if (beltL != null)
            {
                beltL.GetPropertyBlock(mpbCheck);
                resetBeltMag = mpbCheck.GetVector(PresentationMaterials.TrackDeformOffsetPropId).magnitude;
            }
            float maxBogieResetErr = 0f;
            for (int bi = 0; bi < bogieNodes.Count; bi++)
            {
                maxBogieResetErr = Mathf.Max(maxBogieResetErr, Vector3.Distance(bogieNodes[bi].localPosition, bogieRestPos[bi]));
                maxBogieResetErr = Mathf.Max(maxBogieResetErr, QuaternionMaxCompDiff(bogieNodes[bi].localRotation, bogieRestRot[bi]));
            }

            bool bogieOk = !isTrackedBase || (bogieNodes.Count == 4 && bogieMatsRigid && maxBogieAngleDeg > 2f && maxBogieResetErr < 1e-4f);
            bool ok = maxWheelDeltaY >= 0.065f && maxWheelDeltaY <= jounce + 0.002f
                      && maxUp >= 0.065f && maxDown >= 0.060f && waveSpan >= 0.135f
                      && zeroClone && resetBeltMag < 1e-4f && bogieOk;
            string bogieMsg = isTrackedBase ? $"、bogies={bogieNodes.Count}/4(rigid={bogieMatsRigid},ang={maxBogieAngleDeg:F2}°,rst={maxBogieResetErr:E2})" : string.Empty;
            Expect(ok,
                $"履带 {label} 前石(+0.105m)+后沟(-0.100m)形变：负重轮|ΔY|={maxWheelDeltaY:F4}m([0.065,{jounce + 0.002f:F3}])、maxUp={maxUp:F4}m(≥0.065)、maxDown={maxDown:F4}m(≥0.060)、总波浪落差={waveSpan:F4}m(≥0.135)、零克隆={zeroClone}、Reset={resetBeltMag:E2}{bogieMsg}");
            VehicleGroundSystem.Unregister(key);
        }

        private static Transform FindDeepByName(Transform root, string exactName)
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

        // ── 无 [MenuItem] 命令行烘焙入口：重烘 mch_player_tracked_base.prefab ──

        public static void BakeTrackedBasePrefabFromCommandLine()
        {
            bool ok = false;
            try
            {
                ok = FeatureArtGamePrefabBaker.TryBakeOne(
                    "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base",
                    "mch_player_tracked_base",
                    out string log);
                Debug.Log($"[VehicleDynamicsValidate] BakeTrackedBasePrefab ok={ok}\n{log}");
            }
            catch (Exception e)
            {
                Debug.LogError("[VehicleDynamicsValidate] BakeTrackedBasePrefab failed: " + e);
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(ok ? 0 : 1);
            }
        }

        // ── 构建独立场景 Assets/PresentationLab/Scenes/VehicleDynamicsLab.unity ──

        public static void BuildLabSceneFromCommandLine()
        {
            bool ok = false;
            try
            {
                string dir = Path.GetDirectoryName(DynamicsLabScenePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var host = new GameObject("VehicleDynamicsLab");
                host.AddComponent<VehicleDynamicsLabRig>();
                EditorSceneManager.SaveScene(scene, DynamicsLabScenePath);
                AssetDatabase.Refresh();

                string yaml = File.ReadAllText(DynamicsLabScenePath);
                bool clean = !yaml.Contains("Lane_Slope") &&
                             !yaml.Contains("Terrain_SteepSlope") &&
                             !yaml.Contains("Terrain_BigSteps") &&
                             !yaml.Contains("Terrain_BigWave") &&
                             !yaml.Contains("Terrain_CrossMogul") &&
                             !yaml.Contains("[VehicleDynamicsLabContent]") &&
                             !yaml.Contains("Vat100Legion") &&
                             !yaml.Contains("Stress120Zone") &&
                             !yaml.Contains("LabCamera");
                Debug.Log($"[VehicleDynamicsValidate] BuildLabScene ok={clean} path={DynamicsLabScenePath}");
                ok = clean;
            }
            catch (Exception e)
            {
                Debug.LogError("[VehicleDynamicsValidate] BuildLabScene failed: " + e);
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(ok ? 0 : 1);
            }
        }

        // ── 离屏拍摄 M3 跑道与 100 台六足 VAT 展区截图（无 -nographics） ──

        public static void CaptureM3ShotsFromCommandLine()
        {
            Directory.CreateDirectory(EvidenceDir);
            var report = new CaptureReport
            {
                device = $"{SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})",
                colorSpace = QualitySettings.activeColorSpace.ToString(),
                width = ShotWidth,
                height = ShotHeight,
            };

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.LogError("[VehicleDynamicsValidate] CaptureM3Shots requires GPU (remove -nographics).");
                if (Application.isBatchMode) EditorApplication.Exit(2);
                return;
            }

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            GameObject host = new GameObject("VehicleDynamicsLabCapture");
            VehicleDynamicsLabRig rig = host.AddComponent<VehicleDynamicsLabRig>();
            try
            {
                rig.Build();
                rig.SlowMotion = 1f;
                rig.Paused = false;
                for (int i = 0; i < 45; i++)
                {
                    rig.StepSimulation(FixedDt);
                }

                report.stressUnitCount = rig.StressUnitCount;
                report.vatUnitCount = rig.VatUnitCount;
                report.vatUsingMergedAsset = rig.VatUsingMergedAsset;
                Mesh merged = AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
                report.vatVertexCount = merged != null ? merged.vertexCount : -1;

                var presets = new (LabCameraPreset Preset, string FileName)[]
                {
                    (LabCameraPreset.Overview, "track_overview.png"),
                    (LabCameraPreset.CompositeTrack, "track_composite.png"),
                    (LabCameraPreset.StepCloseUp, "track_step_closeup.png"),
                    (LabCameraPreset.SteepSlopeView, "terrain_steep_slope.png"),
                    (LabCameraPreset.BigStepsView, "terrain_big_steps.png"),
                    (LabCameraPreset.BigWaveView, "terrain_big_wave.png"),
                    (LabCameraPreset.CrossMogulView, "terrain_cross_mogul.png"),
                    (LabCameraPreset.VatLegion, "vat_100_legion.png"),
                    (LabCameraPreset.Stress120, "stress_120_zone.png"),
                    (LabCameraPreset.VatCloseUp, "vat_closeup_compare.png"),
                };

                RenderTexture rt = new RenderTexture(ShotWidth, ShotHeight, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
                Texture2D tex = new Texture2D(ShotWidth, ShotHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                try
                {
                    Camera cam = rig.LabCamera;
                    cam.targetTexture = rt;
                    cam.aspect = (float)ShotWidth / ShotHeight;

                    // GPU Warmup: 预渲染 3 帧确保 Unity 6 URP 材质 CBuffer 与 2K 纹理完全上传就绪，杜绝首帧薄荷绿/花屏
                    rig.ApplyCameraPreset(LabCameraPreset.Overview);
                    for (int w = 0; w < 3; w++)
                    {
                        cam.Render();
                    }

                    foreach (var (preset, fileName) in presets)
                    {
                        var shot = new ShotReport { preset = preset.ToString(), file = fileName };
                        try
                        {
                            rig.ApplyCameraPreset(preset);
                            cam.Render();
                            cam.Render();

                            RenderTexture prev = RenderTexture.active;
                            RenderTexture.active = rt;
                            tex.ReadPixels(new Rect(0, 0, ShotWidth, ShotHeight), 0, 0);
                            tex.Apply();
                            RenderTexture.active = prev;

                            Color32[] px = tex.GetPixels32();
                            int magenta = 0;
                            int black = 0;
                            for (int p = 0; p < px.Length; p++)
                            {
                                Color32 c = px[p];
                                if (c.r > 200 && c.b > 200 && c.g < 60) magenta++;
                                if (c.r < 6 && c.g < 6 && c.b < 6) black++;
                            }

                            shot.magentaRatio = (float)magenta / px.Length;
                            shot.blackRatio = (float)black / px.Length;
                            shot.passed = shot.magentaRatio < MagentaMaxRatio && shot.blackRatio < 0.90f;

                            string outPath = Path.Combine(EvidenceDir, fileName);
                            File.WriteAllBytes(outPath, tex.EncodeToPNG());
                        }
                        catch (Exception ex)
                        {
                            shot.passed = false;
                            shot.error = ex.ToString();
                        }

                        if (shot.passed) report.passed++;
                        else report.failed++;
                        report.shots.Add(shot);
                    }

                    // 拍完前 10 张常规视角后再临时定位特定实车，拍摄 3 张底盘形变超近景 + 3 张图2/图3/图5专项对照图（总计 16 张）
                    var closeUpSpecs = new (LabCameraPreset Preset, string FileName, Action Setup, Action FrameCam)[]
                    {
                        (LabCameraPreset.WheelDeformCloseUp, "deform_wheel_closeup.png", () =>
                        {
                            // SteepSlope 第 1 组交叉轴炮弹坑中心 z=15.50f（右前踩深沟 + 右后骑大石，对角平衡交叉轴）
                            rig.SnapDemoVehicleZ(0, 0, 15.50f, true);
                        }, null),
                        (LabCameraPreset.TrackDeformCloseUp, "deform_track_closeup.png", () =>
                        {
                            // SteepSlope 履带车 root 放 z=18.12f（右侧前段压大石 + 后段探深沟，S 形波浪）；挪开相邻掘进车避免遮挡
                            rig.SnapDemoVehicleZ(0, 1, 18.12f, true);
                            rig.SnapDemoVehicleZ(0, 2, 26.0f, true);
                        }, null),
                        (LabCameraPreset.SlopeStepsCloseUp, "deform_slope_steps_closeup.png", () =>
                        {
                            // 错开布置 3 台车攀爬 SteepSlope 内嵌阶坎坡道（z=5.5 / 9.5），低斜侧视展示多车爬阶姿态
                            rig.SnapDemoVehicleZ(0, 0, 6.2f, true);
                            rig.SnapDemoVehicleZ(0, 1, 8.9f, true);
                            rig.SnapDemoVehicleZ(0, 2, 10.7f, true);
                        }, null),
                        (LabCameraPreset.TrackDeformCloseUp, "verify_fig2_colossus_step.png", () =>
                        {
                            // 图 2 对照：BigSteps（地形 1）的 Colossus（5 号）跨阶梯棱角 z=15.5f，挪开相邻 Legged 避免遮挡
                            rig.SnapDemoVehicleZ(1, 5, 15.50f, true);
                            rig.SnapDemoVehicleZ(1, 4, 26.0f, true);
                        }, () =>
                        {
                            MicroReliefSurfaceSampler s = rig.GroundModule != null ? rig.GroundModule.ActiveSampler : MicroReliefSurfaceSampler.CreateCompositeLab();
                            float cx = 0.5f * (MicroReliefSurfaceSampler.LabStepsXMin + MicroReliefSurfaceSampler.LabStepsXMax) + MicroReliefSurfaceSampler.LabLaneOffset5;
                            float cz = 15.50f;
                            s.SampleSurface(new float2(cx, cz), out float gy, out _);
                            cam.orthographic = false;
                            cam.fieldOfView = 34f;
                            cam.transform.position = new Vector3(cx + 3.45f, gy + 0.72f, cz - 1.35f);
                            cam.transform.LookAt(new Vector3(cx + 0.10f, gy + 0.42f, cz + 0.05f), Vector3.up);
                        }),
                        (LabCameraPreset.TrackDeformCloseUp, "verify_fig3_colossus_crest.png", () =>
                        {
                            // 图 3 对照：BigWave（地形 2）正波峰 z=11.25f，将 Colossus 停在 z=11.6f 使车头前半段越峰悬空下垂
                            rig.SnapDemoVehicleZ(2, 5, 11.60f, true);
                            rig.SnapDemoVehicleZ(2, 4, 26.0f, true);
                        }, () =>
                        {
                            MicroReliefSurfaceSampler s = rig.GroundModule != null ? rig.GroundModule.ActiveSampler : MicroReliefSurfaceSampler.CreateCompositeLab();
                            float cx = 0.5f * (MicroReliefSurfaceSampler.LabWaveXMin + MicroReliefSurfaceSampler.LabWaveXMax) + MicroReliefSurfaceSampler.LabLaneOffset5;
                            float cz = 11.60f;
                            s.SampleSurface(new float2(cx, cz), out float gy, out _);
                            cam.orthographic = false;
                            cam.fieldOfView = 34f;
                            cam.transform.position = new Vector3(cx + 3.55f, gy + 0.55f, cz + 0.55f);
                            cam.transform.LookAt(new Vector3(cx + 0.15f, gy + 0.30f, cz + 0.45f), Vector3.up);
                        }),
                        (LabCameraPreset.WheelDeformCloseUp, "verify_fig5_wheeled_front.png", () =>
                        {
                            // 图 5 对照：SteepSlope（地形 0）Wheeled（0 号）停 z=15.50f 交叉轴，正面偏低检查前悬架无白色错位棒子
                            rig.SnapDemoVehicleZ(0, 0, 15.50f, true);
                        }, () =>
                        {
                            MicroReliefSurfaceSampler s = rig.GroundModule != null ? rig.GroundModule.ActiveSampler : MicroReliefSurfaceSampler.CreateCompositeLab();
                            float cx = 0.5f * (MicroReliefSurfaceSampler.LabSlopeXMin + MicroReliefSurfaceSampler.LabSlopeXMax) + MicroReliefSurfaceSampler.LabLaneOffset0;
                            float cz = 15.50f;
                            s.SampleSurface(new float2(cx, cz), out float gy, out _);
                            cam.orthographic = false;
                            cam.fieldOfView = 36f;
                            cam.transform.position = new Vector3(cx + 0.15f, gy + 0.78f, cz + 2.75f);
                            cam.transform.LookAt(new Vector3(cx, gy + 0.42f, cz), Vector3.up);
                        }),
                    };

                    foreach (var (preset, fileName, setup, frameCam) in closeUpSpecs)
                    {
                        var shot = new ShotReport { preset = preset.ToString(), file = fileName };
                        try
                        {
                            setup();
                            for (int s = 0; s < 18; s++)
                            {
                                rig.StepSimulation(FixedDt);
                            }
                            if (frameCam != null)
                            {
                                frameCam();
                            }
                            else
                            {
                                rig.ApplyCameraPreset(preset);
                            }
                            cam.Render();
                            cam.Render();

                            RenderTexture prev = RenderTexture.active;
                            RenderTexture.active = rt;
                            tex.ReadPixels(new Rect(0, 0, ShotWidth, ShotHeight), 0, 0);
                            tex.Apply();
                            RenderTexture.active = prev;

                            Color32[] px = tex.GetPixels32();
                            int magenta = 0;
                            int black = 0;
                            for (int p = 0; p < px.Length; p++)
                            {
                                Color32 c = px[p];
                                if (c.r > 200 && c.b > 200 && c.g < 60) magenta++;
                                if (c.r < 6 && c.g < 6 && c.b < 6) black++;
                            }

                            shot.magentaRatio = (float)magenta / px.Length;
                            shot.blackRatio = (float)black / px.Length;
                            shot.passed = shot.magentaRatio < MagentaMaxRatio && shot.blackRatio < 0.90f;

                            string outPath = Path.Combine(EvidenceDir, fileName);
                            File.WriteAllBytes(outPath, tex.EncodeToPNG());
                        }
                        catch (Exception ex)
                        {
                            shot.passed = false;
                            shot.error = ex.ToString();
                        }
                        finally
                        {
                            rig.ClearDemoPositionOverrides();
                        }

                        if (shot.passed) report.passed++;
                        else report.failed++;
                        report.shots.Add(shot);
                    }

                    cam.targetTexture = null;
                }
                finally
                {
                    Object.DestroyImmediate(rt);
                    Object.DestroyImmediate(tex);
                }

                string reportPath = Path.Combine(EvidenceDir, "report.json");
                File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
                bool vatOk = report.vatUsingMergedAsset && rig.LaneDemosUsingFormalAssets && rig.StressZoneUsingFormalAssets;
                Debug.Log($"[VehicleDynamicsValidate] CaptureM3Shots passed={report.passed} failed={report.failed} vatUsingMergedAsset={report.vatUsingMergedAsset} laneFormal={rig.LaneDemosUsingFormalAssets} stressFormal={rig.StressZoneUsingFormalAssets} vatVertexCount={report.vatVertexCount} report={reportPath}");
                if (!vatOk)
                {
                    Debug.LogError("[VehicleDynamicsValidate] CaptureM3Shots failed: formal 3D assets or 4-Submesh VAT merged asset were not loaded.");
                    report.failed++;
                }
            }
            finally
            {
                rig.Clear();
                if (host != null) Object.DestroyImmediate(host);
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(report.failed == 0 ? 0 : 1);
            }
        }

        [Serializable]
        private sealed class TrackedQaVehicleReport
        {
            public string canonical;
            public int beltCount;
            public int rollerCount;
            public int motionMode;
            public float tileLength;
            public float perimeter;
            public float leftScrollT1;
            public float rightScrollT1;
            public int magentaPixels;
            public float diffRatioOver15;
            public bool passed;
            public string error;
        }

        [Serializable]
        private sealed class TrackedQaProbeReport
        {
            public string device;
            public string outDir;
            public int width;
            public int height;
            public int passed;
            public int failed;
            public List<TrackedQaVehicleReport> vehicles = new List<TrackedQaVehicleReport>();
        }

        /// <summary>
        /// 无 [MenuItem] 命令行 URP 实机履带 QA 拍图入口（影子工程无 -nographics 可直接调用）：
        /// - BINGAMES_TRACK_QA_FILTER：逗号分隔 canonical，空则拍全 9 台；
        /// - BINGAMES_TRACK_QA_OUT：输出目录，默认 f:/Project/BinGames/production/qa/evidence/track_v8_qa。
        /// </summary>
        public static void CaptureTrackedQaShotsFromCommandLine()
        {
            const int W = 960;
            const int H = 720;
            string outDir = Environment.GetEnvironmentVariable("BINGAMES_TRACK_QA_OUT");
            if (string.IsNullOrWhiteSpace(outDir))
            {
                outDir = "f:/Project/BinGames/production/qa/evidence/track_v8_qa";
            }

            Directory.CreateDirectory(outDir);

            string rawFilter = Environment.GetEnvironmentVariable("BINGAMES_TRACK_QA_FILTER") ?? string.Empty;
            var filterSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string tok in rawFilter.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                filterSet.Add(tok.Trim());
            }

            float qaMoveSpeed = 1.73f;
            string rawSpeed = Environment.GetEnvironmentVariable("BINGAMES_TRACK_QA_MOVE_SPEED");
            if (!string.IsNullOrWhiteSpace(rawSpeed) &&
                float.TryParse(rawSpeed.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsedSpeed))
            {
                qaMoveSpeed = parsedSpeed;
            }

            float qaTurnRate = 35f;
            string rawTurn = Environment.GetEnvironmentVariable("BINGAMES_TRACK_QA_TURN_RATE");
            if (!string.IsNullOrWhiteSpace(rawTurn) &&
                float.TryParse(rawTurn.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsedTurn))
            {
                qaTurnRate = parsedTurn;
            }

            var report = new TrackedQaProbeReport
            {
                device = SystemInfo.graphicsDeviceName,
                outDir = outDir,
                width = W,
                height = H,
            };

            Scene tempScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AmbientMode prevAmbientMode = RenderSettings.ambientMode;
            Color prevSky = RenderSettings.ambientSkyColor;
            Color prevEquator = RenderSettings.ambientEquatorColor;
            Color prevGround = RenderSettings.ambientGroundColor;
            Material prevSkybox = RenderSettings.skybox;

            Material groundMat = null;
            Camera cam = null;
            RenderTexture rt = null;
            Texture2D texA = null;
            Texture2D texB = null;
            Texture2D texSide = null;
            Texture2D texSideB = null;
            Texture2D texCmp = null;

            try
            {
                RenderSettings.skybox = null;
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RenderSettings.ambientSkyColor = new Color(0.58f, 0.62f, 0.68f, 1f);
                RenderSettings.ambientEquatorColor = new Color(0.42f, 0.43f, 0.46f, 1f);
                RenderSettings.ambientGroundColor = new Color(0.24f, 0.24f, 0.26f, 1f);

                // ArtPreview 同款三灯照明：主光开柔和阴影以验证 3D 履带块动态阴影无滞留
                CreateTrackedQaLight("QA_KeyLight", new Color(1.0f, 0.98f, 0.94f), 1.6f, LightShadows.Soft, Quaternion.Euler(48f, -38f, 0f));
                CreateTrackedQaLight("QA_FillLight", new Color(0.74f, 0.85f, 1.0f), 0.55f, LightShadows.None, Quaternion.Euler(25f, 135f, 0f));
                CreateTrackedQaLight("QA_RimLight", new Color(0.95f, 0.96f, 1.0f), 0.45f, LightShadows.None, Quaternion.Euler(20f, -155f, 0f));

                GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
                ground.name = "QA_Ground";
                ground.transform.position = Vector3.zero;
                ground.transform.localScale = new Vector3(4f, 1f, 4f);
                Shader litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                groundMat = new Material(litShader) { name = "QA_NeutralGround" };
                if (groundMat.HasProperty("_BaseColor")) groundMat.SetColor("_BaseColor", new Color(0.35f, 0.36f, 0.38f, 1f));
                if (groundMat.HasProperty("_Color")) groundMat.SetColor("_Color", new Color(0.35f, 0.36f, 0.38f, 1f));
                if (groundMat.HasProperty("_Metallic")) groundMat.SetFloat("_Metallic", 0f);
                if (groundMat.HasProperty("_Smoothness")) groundMat.SetFloat("_Smoothness", 0.14f);
                MeshRenderer groundMr = ground.GetComponent<MeshRenderer>();
                if (groundMr != null)
                {
                    groundMr.sharedMaterial = groundMat;
                    groundMr.receiveShadows = true;
                    groundMr.shadowCastingMode = ShadowCastingMode.Off;
                }

                GameObject camGo = new GameObject("QA_Camera");
                cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.28f, 0.30f, 0.34f, 1f);
                cam.fieldOfView = 34f;
                cam.nearClipPlane = 0.05f;
                cam.farClipPlane = 80f;
                cam.allowHDR = false;
                cam.allowMSAA = true;

                rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
                rt.Create();
                texA = new Texture2D(W, H, TextureFormat.RGB24, false);
                texB = new Texture2D(W, H, TextureFormat.RGB24, false);
                texSide = new Texture2D(W, H, TextureFormat.RGB24, false);
                texSideB = new Texture2D(W, H, TextureFormat.RGB24, false);
                texCmp = new Texture2D(W * 3, H, TextureFormat.RGB24, false);
                cam.targetTexture = rt;
                cam.aspect = (float)W / H;

                foreach (string prefabPath in AllTrackedPrefabPaths)
                {
                    string canonical = Path.GetFileNameWithoutExtension(prefabPath);
                    if (filterSet.Count > 0 && !filterSet.Contains(canonical))
                    {
                        continue;
                    }

                    var item = new TrackedQaVehicleReport { canonical = canonical };
                    GameObject inst = null;
                    try
                    {
                        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                        if (prefab == null)
                        {
                            throw new FileNotFoundException($"Prefab missing: {prefabPath}");
                        }

                        inst = Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
                        inst.name = canonical;

                        Bounds b = ComputeHierarchyBounds(inst);
                        float radius = Mathf.Max(0.8f, b.extents.magnitude);
                        Vector3 focus = b.center + new Vector3(0f, -b.extents.y * 0.12f, 0f);

                        // 检查主履带带面材质属性
                        foreach (Renderer r in inst.GetComponentsInChildren<Renderer>(true))
                        {
                            if (r == null || r.name.IndexOf("p_track_belt", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            Material m = r.sharedMaterial;
                            if (m != null)
                            {
                                item.motionMode = m.HasProperty("_TrackMotionMode") ? Mathf.RoundToInt(m.GetFloat("_TrackMotionMode")) : 0;
                                item.tileLength = m.HasProperty(PresentationMaterials.TrackTileLengthPropId) ? m.GetFloat(PresentationMaterials.TrackTileLengthPropId) : 0.36f;
                                item.perimeter = m.HasProperty("_TrackLoopS1") ? m.GetVector("_TrackLoopS1").w : 0f;
                                break;
                            }
                        }

                        var driver = new TrackedLocomotionDriver();
                        driver.Bind(inst.transform);
                        item.beltCount = driver.BeltCount;
                        item.rollerCount = driver.RollerCount;

                        // 45° 高俯视 3/4 前左视角（Unity 轴向：+X 车头前、+Y 上、+Z 左）
                        Vector3 dir45 = new Vector3(0.62f, 0.72f, 0.62f).normalized;
                        cam.transform.position = focus + dir45 * (radius * 2.55f);
                        cam.transform.LookAt(focus, Vector3.up);

                        // Warmup + 拍 t=0 静止图
                        cam.Render();
                        RenderCameraToTexture(cam, rt, texA);
                        File.WriteAllBytes(Path.Combine(outDir, $"gpu_{canonical}_t0.png"), texA.EncodeToPNG());

                        // 推进 t=0.5s（支持环境变量覆盖 MoveSpeed / TurnRate，避免链节距整数倍重合）
                        driver.Update(0.5f, new VehicleRigSignals { MoveSpeed = qaMoveSpeed, TurnRate = qaTurnRate });
                        item.leftScrollT1 = driver.LeftBeltScroll;
                        item.rightScrollT1 = driver.RightBeltScroll;

                        RenderCameraToTexture(cam, rt, texB);
                        File.WriteAllBytes(Path.Combine(outDir, $"gpu_{canonical}_t1.png"), texB.EncodeToPNG());

                        // 低机位正侧近景：先在 t=0.5s 状态拍 texSideB，再 Reset 在同一机位拍 t=0 静止图 texSide（避免前铲遮挡短履带误判）
                        Vector3 sideFocus = new Vector3(b.center.x, b.min.y + b.size.y * 0.44f, b.center.z);
                        float sideDist = Mathf.Max(b.size.x * 1.12f, b.size.y * 2.0f) + b.extents.z;
                        cam.transform.position = sideFocus + new Vector3(0.06f * radius, 0.14f * radius, -sideDist);
                        cam.transform.LookAt(sideFocus, Vector3.up);
                        RenderCameraToTexture(cam, rt, texSideB);

                        driver.Reset();
                        RenderCameraToTexture(cam, rt, texSide);
                        File.WriteAllBytes(Path.Combine(outDir, $"gpu_{canonical}_side.png"), texSide.EncodeToPNG());

                        // 统计粉红错误像素与 t0/t1 差分（45° 与正侧近景取最大），并拼装 t0 | t1 | 4x Diff 图
                        Color32[] pxA = texA.GetPixels32();
                        Color32[] pxB = texB.GetPixels32();
                        Color32[] pxS = texSide.GetPixels32();
                        Color32[] pxSB = texSideB.GetPixels32();
                        int magenta = CountMagentaPixels(pxA) + CountMagentaPixels(pxB) + CountMagentaPixels(pxS) + CountMagentaPixels(pxSB);
                        int diffOver15 = 0;
                        int sideDiffOver15 = 0;

                        Color32[] cmpPx = new Color32[W * 3 * H];
                        for (int y = 0; y < H; y++)
                        {
                            int rowSrc = y * W;
                            int rowDst = y * (W * 3);
                            for (int x = 0; x < W; x++)
                            {
                                Color32 a = pxA[rowSrc + x];
                                Color32 bPx = pxB[rowSrc + x];
                                int dr = Mathf.Abs(bPx.r - a.r);
                                int dg = Mathf.Abs(bPx.g - a.g);
                                int db = Mathf.Abs(bPx.b - a.b);
                                int dMax = Mathf.Max(dr, Mathf.Max(dg, db));
                                if (dMax > 15) diffOver15++;

                                Color32 sA = pxS[rowSrc + x];
                                Color32 sB = pxSB[rowSrc + x];
                                int sMax = Mathf.Max(Mathf.Abs(sB.r - sA.r), Mathf.Max(Mathf.Abs(sB.g - sA.g), Mathf.Abs(sB.b - sA.b)));
                                if (sMax > 15) sideDiffOver15++;

                                byte hr = (byte)Mathf.Clamp(dMax * 4, 0, 255);
                                byte hg = (byte)Mathf.Clamp(dMax * 2, 0, 255);
                                byte hb = (byte)Mathf.Clamp(dMax / 2, 0, 255);

                                cmpPx[rowDst + x] = a;
                                cmpPx[rowDst + W + x] = bPx;
                                cmpPx[rowDst + W * 2 + x] = new Color32(hr, hg, hb, 255);
                            }
                        }

                        texCmp.SetPixels32(cmpPx);
                        texCmp.Apply();
                        File.WriteAllBytes(Path.Combine(outDir, $"gpu_{canonical}_compare.png"), texCmp.EncodeToPNG());

                        float diffRatio45 = (float)diffOver15 / pxA.Length;
                        float sideDiffRatio = (float)sideDiffOver15 / pxS.Length;
                        item.magentaPixels = magenta;
                        item.diffRatioOver15 = Mathf.Max(diffRatio45, sideDiffRatio);
                        item.passed = item.beltCount >= 2 && item.rollerCount >= 8 && item.magentaPixels == 0 && item.diffRatioOver15 > 0.001f;
                    }
                    catch (Exception ex)
                    {
                        item.passed = false;
                        item.error = ex.ToString();
                    }
                    finally
                    {
                        if (inst != null) Object.DestroyImmediate(inst);
                    }

                    if (item.passed) report.passed++;
                    else report.failed++;
                    report.vehicles.Add(item);
                }

                string reportPath = Path.Combine(outDir, "gpu_probe_report.json");
                File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
                Debug.Log($"[VehicleDynamicsValidate] CaptureTrackedQaShotsFromCommandLine passed={report.passed} failed={report.failed} outDir={outDir} report={reportPath}");
            }
            finally
            {
                if (cam != null) cam.targetTexture = null;
                if (rt != null)
                {
                    if (RenderTexture.active == rt) RenderTexture.active = null;
                    rt.Release();
                    Object.DestroyImmediate(rt);
                }
                if (texA != null) Object.DestroyImmediate(texA);
                if (texB != null) Object.DestroyImmediate(texB);
                if (texSide != null) Object.DestroyImmediate(texSide);
                if (texSideB != null) Object.DestroyImmediate(texSideB);
                if (texCmp != null) Object.DestroyImmediate(texCmp);
                if (groundMat != null) Object.DestroyImmediate(groundMat);

                RenderSettings.ambientMode = prevAmbientMode;
                RenderSettings.ambientSkyColor = prevSky;
                RenderSettings.ambientEquatorColor = prevEquator;
                RenderSettings.ambientGroundColor = prevGround;
                RenderSettings.skybox = prevSkybox;
                _ = tempScene;
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(report.failed == 0 ? 0 : 1);
            }
        }

        private static Light CreateTrackedQaLight(string name, Color color, float intensity, LightShadows shadows, Quaternion rot)
        {
            var go = new GameObject(name);
            go.transform.rotation = rot;
            Light l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.color = color;
            l.intensity = intensity;
            l.shadows = shadows;
            l.shadowStrength = 0.78f;
            return l;
        }

        private static Bounds ComputeHierarchyBounds(GameObject root)
        {
            Renderer[] rends = root.GetComponentsInChildren<Renderer>(true);
            bool has = false;
            Bounds bounds = new Bounds(root.transform.position, Vector3.one);
            for (int i = 0; i < rends.Length; i++)
            {
                if (rends[i] == null) continue;
                if (!has)
                {
                    bounds = rends[i].bounds;
                    has = true;
                }
                else
                {
                    bounds.Encapsulate(rends[i].bounds);
                }
            }

            return bounds;
        }

        private static void RenderCameraToTexture(Camera cam, RenderTexture rt, Texture2D dst)
        {
            cam.Render();
            cam.Render();
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            dst.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            dst.Apply();
            RenderTexture.active = prev;
        }

        private static int CountMagentaPixels(Color32[] px)
        {
            int count = 0;
            for (int i = 0; i < px.Length; i++)
            {
                Color32 c = px[i];
                if (c.r > 200 && c.b > 200 && c.g < 60) count++;
            }

            return count;
        }

        private static float QuaternionMaxCompDiff(Quaternion a, Quaternion b)
        {
            float dPos = Mathf.Max(
                Mathf.Max(Mathf.Abs(a.x - b.x), Mathf.Abs(a.y - b.y)),
                Mathf.Max(Mathf.Abs(a.z - b.z), Mathf.Abs(a.w - b.w)));
            float dNeg = Mathf.Max(
                Mathf.Max(Mathf.Abs(a.x + b.x), Mathf.Abs(a.y + b.y)),
                Mathf.Max(Mathf.Abs(a.z + b.z), Mathf.Abs(a.w + b.w)));
            return Mathf.Min(dPos, dNeg);
        }
    }
}
