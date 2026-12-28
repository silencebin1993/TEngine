// M3 / PL-VEH-03a / PL-VEH-06 / PL-VEH-08 车辆贴地悬挂、四类行走机构与六足 VAT 量化自检、场景构建及离屏拍图（无 [MenuItem]）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
                               && shaderOk && instancingOk && repeatWrapOk
                               && beltsScrolled && diffScrollOk && rotatedWheels >= 8
                               && zeroClone && resetZeroOk;
                if (modelOk)
                {
                    passedModels++;
                }
                else
                {
                    failures.Add($"{modelName}(belts={driver.BeltCount},rollers={driver.RollerCount},rotWheels={rotatedWheels},sh={shaderOk},inst={instancingOk},rep={repeatWrapOk},sc={beltsScrolled},diff={diffScrollOk},noClone={zeroClone},rst={resetZeroOk})");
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
                int leggedSharedCount = 0;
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
                        if (info.UsingSharedVatMaterials) leggedSharedCount++;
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
                                leggedSharedCount == 4;
                Expect(layoutOk,
                    $"大起伏实验室编制（4地形×6底盘=24台正式资产、VAT共享零克隆）：terrains={rig.TerrainCount}/4, vehicles={rig.LaneDemoVehicleCount}/24, distinctPairs={distinctPairs}/24, formal={formalCount}/24, laneFormal={rig.LaneDemosUsingFormalAssets}, vatMerged={rig.VatUsingMergedAsset}, vatShared={rig.VatAllInstancesShareMaterials}, leggedShared={leggedSharedCount}/{leggedCount}");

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
