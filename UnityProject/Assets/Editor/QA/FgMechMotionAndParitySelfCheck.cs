using System;
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Campaign.Regions;
using GameLogic.EditorTools;
using GameLogic.View.Presentation;
using GameLogic.View.Presentation.Art;
using GameLogic.View.Presentation.Vehicle;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BinGames.EditorTools.QA
{
    /// <summary>
    /// 机体移动防桶滚自转、真模 Slot C 贴坡悬挂与调试场景全部特性接入回归自检：
    /// 1) 正式 ArtAnchor -> Prefab 两层装配下，mch_player_wheeled_base 四轮绑定准确（4 轮 / 2 前轮），整车前进 60 帧零桶滚自转，mch_player_worm_drill_base 零整座炮塔甩转；
    /// 2) 直线 / 90° 转弯 / 15° 上坡 / 15° 下坡 / 10° 横坡每段 60 帧，断言朝向-速度夹角收敛、零异常陀螺振荡、父根恒 identity、真模 ArtAnchor (Slot C) 贴坡俯仰/侧倾收敛；
    /// 3) 悬浮底盘右乘俯仰零侧滚、0.08m 基础离地间隙到位、不与 VehicleRigSystem 双倍起伏；
    /// 4) GenV6 外部连续地形回调下（ActiveSampler == Flat），ChassisDeformationRig 轮式/履带形变实时激活；
    /// 5) 六足 18 关节世界锁脚 IK 在高程 y=+3.5m 外部斜坡上脚掌贴合坡面（不锁死 y=0）；
    /// 6) 机载炮塔 j_turret_yaw 独立跟踪、炮管后坐、底盘后坐冲量与 ArtSecondaryJointSystem 次级关节全部实时更新。
    /// </summary>
    public static class FgMechMotionAndParitySelfCheck
    {
        private const string ReportPrefix = "[FgMechMotionAndParitySelfCheck]";
        private const float FixedDt = 1f / 60f;

        [MenuItem("QA/机体移动与调试特性回归自检")]
        public static void RunFromMenu()
        {
            RunAll(exitOnFinish: false);
        }

        public static void RunBatch()
        {
            RunAll(exitOnFinish: true);
        }

        private static bool RunAll(bool exitOnFinish)
        {
            var failures = new List<string>();
            int checks = 0;

            void Expect(bool cond, string label)
            {
                checks++;
                if (cond)
                {
                    Debug.Log($"{ReportPrefix} ✓ {label}");
                }
                else
                {
                    failures.Add(label);
                    Debug.LogError($"{ReportPrefix} ✗ {label}");
                }
            }

            try
            {
                TestWheeledAndWormDrillNoFalseSpin(Expect);
                TestStraightTurnSlopeConvergenceAndSlotC(Expect);
                TestHoverAxisAndClearance(Expect);
                TestExternalTerrainChassisDeformation(Expect);
                TestHexapodIkHighSlopeFootPlanting(Expect);
                TestMountedTurretTrackingRecoilAndSecondaryJoints(Expect);
            }
            catch (Exception ex)
            {
                failures.Add($"未捕获异常: {ex}");
                Debug.LogException(ex);
            }
            finally
            {
                CleanupAllSystems();
            }

            bool ok = failures.Count == 0;
            Debug.Log(ok
                ? $"{ReportPrefix} 全部通过：checks={checks}, passed={checks}, failed=0"
                : $"{ReportPrefix} 存在失败：checks={checks}, passed={checks - failures.Count}, failed={failures.Count}");
            if (exitOnFinish)
            {
                EditorApplication.Exit(ok ? 0 : 1);
            }
            return ok;
        }

        private static void CleanupAllSystems()
        {
            VehicleGroundModule.SetGlobalExternalHeightSampler(null);
            LeggedIkGaitSystem.SetCustomSurfaceProvider(null);
            LeggedIkGaitSystem.SetCustomTerrainHeightProvider(null);
            LeggedIkGaitSystem.ClearSurfaceSamplerOverride();
            FormalArtRuntimeBridge.ClearAllBindings();
            ArtViewFactory.ClearAll();
            ArtViewFactory.ResetOverrides();
            VehicleRigSystem.Clear();
            VehicleGroundSystem.Clear();
            LeggedIkGaitSystem.Clear();
            TurretRigSystem.Clear();
            ArtSecondaryJointSystem.Clear();
            PresentationHost.UnregisterAll();
            PresentationFeatureRegistry.ResetToDefaults();
            PresentationHost.DestroyRoot();
        }

        private static void ResetTestHost(
            out EditorArtAssetSource source,
            out VehicleRigModule rigMod,
            out VehicleGroundModule groundMod,
            out LocomotionDriverModule locoMod,
            out LeggedIkGaitModule ikMod,
            out PresentationArtModule artMod,
            out TurretRigModule turretMod)
        {
            CleanupAllSystems();
            source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);

            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.TurretRigId, true);

            rigMod = new VehicleRigModule();
            groundMod = new VehicleGroundModule();
            locoMod = new LocomotionDriverModule();
            ikMod = new LeggedIkGaitModule();
            artMod = new PresentationArtModule();
            turretMod = new TurretRigModule();

            PresentationHost.Register(rigMod);
            PresentationHost.Register(groundMod);
            PresentationHost.Register(locoMod);
            PresentationHost.Register(ikMod);
            PresentationHost.Register(artMod);
            PresentationHost.Register(turretMod);
        }

        private static PresentationFrame MakeFrame(double t, long tick)
        {
            return new PresentationFrame(FixedDt, FixedDt, t, tick, 0f, false, true, HomeValleyLayout.RegionId, null, 1f, 1f, t);
        }

        private static Transform FindDeep(Transform root, string exactName)
        {
            if (root == null) return null;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform c = root.GetChild(i);
                if (string.Equals(c.name, exactName, StringComparison.Ordinal))
                {
                    return c;
                }
                Transform d = FindDeep(c, exactName);
                if (d != null)
                {
                    return d;
                }
            }
            return null;
        }

        // ── M1. 正式 ArtAnchor -> Prefab 两层装配防桶滚自转与钻头防甩转 ─────────────────────────

        private static void TestWheeledAndWormDrillNoFalseSpin(Action<bool, string> expect)
        {
            ResetTestHost(out _, out _, out _, out LocomotionDriverModule locoMod, out _, out _, out _);
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "QA_Mech_Wheeled_Erc001";
            try
            {
                const int key = 7101;
                go.transform.position = new Vector3(0f, 1f, 0f);
                go.transform.rotation = Quaternion.identity;

                ArtInstanceHandle handle = ArtViewFactory.DressAsync(
                    go,
                    "machine",
                    HomeValleyLayout.Erc001ChassisId,
                    ArtAnchorLayout.UnitCapsule,
                    weaponContentId: "comp_worm_drill").GetAwaiter().GetResult();

                expect(handle != null && handle.HasActiveArt, "M1a 真实装配 mch_player_wheeled_base + comp_worm_drill 成功");
                Transform anchor = handle != null ? handle.transform : null;
                Transform modelRoot = anchor != null && anchor.childCount > 0 ? anchor.GetChild(0) : null;
                Transform wheelFl = FindDeep(modelRoot, "p_wheel_fl");
                Transform drillWeapon = FindDeep(modelRoot, "mch_player_worm_drill_base");
                expect(modelRoot != null && wheelFl != null && drillWeapon != null,
                    $"M1b 装配层级完整（model={modelRoot?.name}, wheel={wheelFl?.name}, weapon={drillWeapon?.name}）");

                int targetKey = go.GetInstanceID();
                bool hasDriver = locoMod.TryGetWheeledDriver(targetKey, out WheeledLocomotionDriver wd);
                expect(hasDriver && wd.WheelCount == 4 && wd.FrontWheelCount == 2,
                    $"M1c WheeledLocomotionDriver 精准绑定 4 真轮（WheelCount={wd?.WheelCount ?? -1}, Front={wd?.FrontWheelCount ?? -1}，未误绑整车 Prefab 根）");

                // 额外验证 HoverBurrowLocomotionDriver 直接绑定含 mch_player_worm_drill_base 的 ArtAnchor 时绝不误旋武器根
                var drillGuard = new HoverBurrowLocomotionDriver();
                drillGuard.Bind(anchor, modelRoot, enableHoverMotion: false);
                Quaternion drillWeaponRest = drillWeapon != null ? drillWeapon.localRotation : Quaternion.identity;

                // 绑定 VehicleRigSystem（与正式 VehicleRigAdapter 同口径）并以 7.8 m/s 直线推进 60 帧
                Transform sil = new GameObject("Silhouette").transform;
                sil.SetParent(go.transform, false);
                VehicleRigSystem.Register(key, go, null, -1, VehicleArchetype.Wheel, sil, null);
                VehicleRigSystem.ReplaceNode(key, 2, anchor);
                locoMod.RebindKey(targetKey, key);

                double t = 1.0;
                const double speed = 7.8;
                float maxModelRootErrDeg = 0f;
                float maxDrillWeaponErrDeg = 0f;
                Quaternion wheelFlStart = wheelFl != null ? wheelFl.localRotation : Quaternion.identity;
                float wheelAngleAccum = 0f;
                Quaternion wheelPrev = wheelFlStart;

                for (int f = 0; f < 60; f++)
                {
                    double zPrev = f * speed * FixedDt;
                    double zNow = (f + 1) * speed * FixedDt;
                    VehicleRigSystem.SetSyntheticInput(key, new double2(0.0, zPrev), new double2(0.0, zNow), new float2(0f, 1f), false);
                    go.transform.position = new Vector3(0f, 1f, (float)zNow);
                    t += FixedDt;
                    PresentationHost.Tick(MakeFrame(t, f + 1));
                    drillGuard.Update(FixedDt, (float)speed);

                    if (modelRoot != null)
                    {
                        maxModelRootErrDeg = Mathf.Max(maxModelRootErrDeg, Quaternion.Angle(modelRoot.localRotation, ArtViewFactory.ModelForwardAlignment));
                    }
                    if (drillWeapon != null)
                    {
                        maxDrillWeaponErrDeg = Mathf.Max(maxDrillWeaponErrDeg, Quaternion.Angle(drillWeapon.localRotation, drillWeaponRest));
                    }
                    if (wheelFl != null)
                    {
                        wheelAngleAccum += Quaternion.Angle(wheelPrev, wheelFl.localRotation);
                        wheelPrev = wheelFl.localRotation;
                    }
                }

                expect(maxModelRootErrDeg < 0.01f,
                    $"M1d 轮式机体 7.8m/s 前进 60 帧 Prefab 根零桶滚自转（maxErr={maxModelRootErrDeg:F4}° < 0.01°）");
                expect(drillGuard.SpinnerCount == 0 && maxDrillWeaponErrDeg < 0.01f,
                    $"M1e 挂载 mch_player_worm_drill_base 零整座武器甩转（spinners={drillGuard.SpinnerCount}, maxErr={maxDrillWeaponErrDeg:F4}°）");
                // 60 帧前进 7.8m，轮半径 0.21m => 理论总滚角 ≈ 2128°（允许极小采样误差）
                expect(wheelAngleAccum > 1800f && wheelAngleAccum < 2500f,
                    $"M1f 真车轮 p_wheel_fl 按真实轮径稳定滚动（累计转角={wheelAngleAccum:F1}°）");
            }
            finally
            {
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
            }
        }

        // ── M2. 直线 / 90°转弯 / 15°上坡 / 15°下坡 / 10°横坡 60+ 帧动力学与 Slot C 贴坡断言 ───────

        private static void TestStraightTurnSlopeConvergenceAndSlotC(Action<bool, string> expect)
        {
            ResetTestHost(out _, out _, out _, out LocomotionDriverModule locoMod, out _, out _, out _);
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "QA_Mech_Slope_Erc001";
            try
            {
                const int key = 7201;
                go.transform.position = new Vector3(0f, 1f, 0f);
                go.transform.rotation = Quaternion.identity;

                ArtInstanceHandle handle = ArtViewFactory.DressAsync(
                    go,
                    "machine",
                    HomeValleyLayout.Erc001ChassisId,
                    ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                Transform anchor = handle != null ? handle.transform : null;
                Transform sil = new GameObject("Silhouette").transform;
                sil.SetParent(go.transform, false);

                VehicleRigSystem.Register(key, go, null, -1, VehicleArchetype.Wheel, sil, null);
                VehicleRigSystem.ReplaceNode(key, 2, anchor);
                VehicleRigSystem.SetGroundCompliance(key, 0.900f, 0.755f, 0.155f, 0.160f, 0.110f);
                locoMod.RebindKey(go.GetInstanceID(), key);

                // 解析连续地形：
                // z in [0,12): 平地 y=0
                // z in [12,32): 15° 上坡
                // z in [32,42): 平台
                // z in [42,62): 15° 下坡
                // z >= 90: 横坡区（绕 Z 方向 10° 坡，沿 +X 行驶时右侧/左侧产生明确侧倾）
                float tan15 = Mathf.Tan(15f * Mathf.Deg2Rad);
                float tan10 = Mathf.Tan(10f * Mathf.Deg2Rad);
                float hTop = tan15 * 20f;
                Func<float, float, float> terrainFn = (wx, wz) =>
                {
                    if (wz >= 90f)
                    {
                        return (wz - 100f) * tan10;
                    }
                    if (wz < 12f) return 0f;
                    if (wz < 32f) return (wz - 12f) * tan15;
                    if (wz < 42f) return hTop;
                    if (wz < 62f) return hTop - (wz - 42f) * tan15;
                    return 0f;
                };

                VehicleGroundModule.SetGlobalExternalHeightSampler(terrainFn, maxPitchDeg: 26f, maxRollDeg: 22f);

                double t = 10.0;
                long tick = 0;
                float maxRootRotErr = 0f;

                void StepPose(double2 prev, double2 pos)
                {
                    float gy = terrainFn((float)pos.x, (float)pos.y);
                    VehicleRigSystem.SetSyntheticInput(key, prev, pos, float2.zero, false);
                    go.transform.position = new Vector3((float)pos.x, gy + 1.0f, (float)pos.y);
                    t += FixedDt;
                    tick++;
                    PresentationHost.Tick(MakeFrame(t, tick));
                    maxRootRotErr = Mathf.Max(maxRootRotErr, Quaternion.Angle(go.transform.rotation, Quaternion.identity));
                }

                // 段 1：平地直线 60 帧（+Z，速度 6 m/s）
                double2 cur = new double2(0.0, 2.0);
                double stepDist = 6.0 * FixedDt;
                float maxStraightHeadingErr = 0f;
                float maxStraightDeltaYaw = 0f;
                int yawSignReversals = 0;
                float prevYaw = 0f;
                float prevDy = 0f;
                for (int f = 0; f < 60; f++)
                {
                    double2 next = cur + new double2(0.0, stepDist);
                    StepPose(cur, next);
                    cur = next;
                    float yaw = VehicleRigSystem.YawDegOf(key);
                    if (f >= 30)
                    {
                        Vector3 anchorFwd = anchor.forward;
                        anchorFwd.y = 0f;
                        float headingErr = Vector3.Angle(anchorFwd.normalized, Vector3.forward);
                        maxStraightHeadingErr = Mathf.Max(maxStraightHeadingErr, headingErr);
                        float dy = Mathf.DeltaAngle(prevYaw, yaw);
                        maxStraightDeltaYaw = Mathf.Max(maxStraightDeltaYaw, Mathf.Abs(dy));
                        if (Mathf.Abs(dy) > 1e-3f && Mathf.Abs(prevDy) > 1e-3f && Mathf.Sign(dy) != Mathf.Sign(prevDy))
                        {
                            yawSignReversals++;
                        }
                        prevDy = dy;
                    }
                    prevYaw = yaw;
                }

                expect(maxStraightHeadingErr < 1.0f && maxStraightDeltaYaw < 0.2f && yawSignReversals <= 1,
                    $"M2a 直线前进 60 帧朝向收敛零抖动（maxHeadingErr={maxStraightHeadingErr:F3}°, max|ΔYaw|={maxStraightDeltaYaw:F4}°, reversals={yawSignReversals}）");

                // 段 2：90° 右转沿 +X 跑 60 帧
                float maxSteerSeen = 0f;
                for (int f = 0; f < 60; f++)
                {
                    double2 next = cur + new double2(stepDist, 0.0);
                    StepPose(cur, next);
                    cur = next;
                    if (VehicleRigSystem.TryGetSignals(key, out VehicleRigSignals sig))
                    {
                        maxSteerSeen = Mathf.Max(maxSteerSeen, Mathf.Abs(sig.SteerAngle));
                    }
                }
                Vector3 fwdAfterTurn = anchor.forward;
                fwdAfterTurn.y = 0f;
                float turnEndErr = Vector3.Angle(fwdAfterTurn.normalized, Vector3.right);
                expect(turnEndErr < 1.0f && maxSteerSeen > 5f && maxSteerSeen <= 35.01f,
                    $"M2b 90°转弯 60 帧平滑收敛且前轮转向限幅（endErr={turnEndErr:F3}°, maxSteer={maxSteerSeen:F1}° ≤ 35°）");

                // 段 3：15° 上坡（z = 16 -> 22，沿 +Z 跑 60 帧）
                cur = new double2(0.0, 16.0);
                StepPose(cur, cur); // 复位到坡面起点
                for (int f = 0; f < 60; f++)
                {
                    double2 next = cur + new double2(0.0, stepDist);
                    StepPose(cur, next);
                    cur = next;
                }
                float uphillNoseDeg = Mathf.Asin(Mathf.Clamp(anchor.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                bool gotUphillPose = VehicleGroundModule.TryGetAnyGroundPose(key, out VehicleGroundPose uphillPose);
                expect(gotUphillPose && uphillPose.Active != 0 && uphillNoseDeg >= 10f && uphillNoseDeg <= 18f,
                    $"M2c 15°上坡真模 Slot C (ArtAnchor) 抬头贴坡（nosePitch={uphillNoseDeg:F2}° ∈ [10,18], groundPitch={uphillPose.GroundPitchDeg:F2}°）");

                // 段 4：15° 下坡（z = 46 -> 52，沿 +Z 跑 60 帧，然后停稳 30 帧测收敛）
                cur = new double2(0.0, 46.0);
                StepPose(cur, cur);
                for (int f = 0; f < 60; f++)
                {
                    double2 next = cur + new double2(0.0, stepDist);
                    StepPose(cur, next);
                    cur = next;
                }
                float downhillNoseDeg = Mathf.Asin(Mathf.Clamp(anchor.forward.y, -1f, 1f)) * Mathf.Rad2Deg;

                // 停稳 30 帧预热 + 30 帧观测俯仰稳定
                for (int f = 0; f < 30; f++)
                {
                    StepPose(cur, cur);
                }
                float maxSettledDeltaPitch = 0f;
                float prevNose = Mathf.Asin(Mathf.Clamp(anchor.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                for (int f = 0; f < 30; f++)
                {
                    StepPose(cur, cur);
                    float nowNose = Mathf.Asin(Mathf.Clamp(anchor.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    maxSettledDeltaPitch = Mathf.Max(maxSettledDeltaPitch, Mathf.Abs(nowNose - prevNose));
                    prevNose = nowNose;
                }
                expect(downhillNoseDeg <= -10f && downhillNoseDeg >= -18f && maxSettledDeltaPitch <= 0.2f,
                    $"M2d 15°下坡真模 Slot C 低头贴坡且停稳收敛（nosePitch={downhillNoseDeg:F2}° ∈ [-18,-10], settled|ΔPitch|={maxSettledDeltaPitch:F4}° ≤ 0.2°）");

                // 段 5：10° 横坡（z = 100，沿 +X 跑 60 帧）
                cur = new double2(0.0, 100.0);
                StepPose(cur, cur);
                for (int f = 0; f < 60; f++)
                {
                    double2 next = cur + new double2(stepDist, 0.0);
                    StepPose(cur, next);
                    cur = next;
                }
                float crossSlopeRollDeg = Mathf.Abs(Mathf.Asin(Mathf.Clamp(anchor.right.y, -1f, 1f)) * Mathf.Rad2Deg);
                expect(crossSlopeRollDeg >= 6f && crossSlopeRollDeg <= 12f,
                    $"M2e 10°横坡真模 Slot C 侧倾贴坡（|roll|={crossSlopeRollDeg:F2}° ∈ [6,12]）");
                expect(maxRootRotErr < 0.001f,
                    $"M2f 全程父根保持 Quaternion.identity 零歪根（maxRootRotErr={maxRootRotErr:F5}°）");
            }
            finally
            {
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
            }
        }

        // ── M3. 悬浮底盘右乘俯仰零侧滚 + 0.08m 基础离地间隙 + 防双倍起伏 ─────────────────────────

        private static void TestHoverAxisAndClearance(Action<bool, string> expect)
        {
            ResetTestHost(out _, out _, out _, out LocomotionDriverModule locoMod, out _, out _, out _);
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "QA_Mech_Hover";
            try
            {
                go.transform.position = new Vector3(0f, 1f, 0f);
                go.transform.rotation = Quaternion.identity;

                ArtInstanceHandle handle = ArtViewFactory.DressAsync(
                    go,
                    "machine",
                    "chassis_hover",
                    ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();

                Transform anchor = handle != null ? handle.transform : null;
                Transform modelChild = anchor != null && anchor.childCount > 0 ? anchor.GetChild(0) : null;
                expect(handle != null && handle.HasActiveArt && modelChild != null, "M3a 悬浮底盘 mch_player_hover_base 装配成功");

                float baseLiftY = modelChild != null ? modelChild.localPosition.y : 0f;
                bool hasDriver = locoMod.TryGetHoverBurrowDriver(go.GetInstanceID(), out HoverBurrowLocomotionDriver runtimeHover);
                expect(baseLiftY >= 0.079f && hasDriver && !runtimeHover.HoverMotionEnabled && runtimeHover.SpinnerCount >= 2,
                    $"M3b 悬浮玩家机基础抬升 0.08m（y={baseLiftY:F3}m）、禁双重晃动（hoverMotion={runtimeHover?.HoverMotionEnabled}）、升力扇={runtimeHover?.SpinnerCount ?? 0}");

                // 独立验证 HoverBurrowLocomotionDriver 开启俯仰时右乘绕模型左轴抬头/低头，绝不产生绕前进轴侧滚
                var pitchTest = new HoverBurrowLocomotionDriver();
                pitchTest.Bind(anchor, modelChild, enableHoverMotion: true, bobAmplitude: 0f);
                for (int f = 0; f < 10; f++)
                {
                    pitchTest.Update(FixedDt, moveSpeed: f * 1.2f);
                }
                // modelChild.right 是模型 +X（车头前向），modelChild.forward 是模型 +Z（左翼）
                float nosePitchY = modelChild != null ? Mathf.Abs(modelChild.right.y) : 0f;
                float wingRollY = modelChild != null ? Mathf.Abs(modelChild.forward.y) : 1f;
                pitchTest.Reset();
                expect(nosePitchY > 0.02f && wingRollY < 0.001f,
                    $"M3c 悬浮右乘俯仰轴向精确（|车头Y|={nosePitchY:F4} > 0.02, |左翼侧滚Y|={wingRollY:F5} < 0.001）");
            }
            finally
            {
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
            }
        }

        // ── M4. GenV6 外部连续地形下 ChassisDeformationRig（轮式+履带）全面激活 ───────────────────

        private static void TestExternalTerrainChassisDeformation(Action<bool, string> expect)
        {
            ResetTestHost(out _, out _, out VehicleGroundModule groundMod, out LocomotionDriverModule locoMod, out _, out _, out _);
            var wheelGo = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            var trackGo = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            wheelGo.name = "QA_Deform_Wheeled";
            trackGo.name = "QA_Deform_Tracked";
            try
            {
                // 保持 groundMod.ActiveSampler 为 Flat，仅注入外部连续高度采样回调（精确复现 GenV6 运行态）
                Func<float, float, float> bumpyGenV6 = (wx, wz) => 0.14f * Mathf.Sin(wx * 1.35f) * Mathf.Cos(wz * 1.35f) + 2.0f;
                VehicleGroundModule.SetGlobalExternalHeightSampler(bumpyGenV6, maxPitchDeg: 26f, maxRollDeg: 22f);

                wheelGo.transform.position = new Vector3(1f, bumpyGenV6(1f, 0f) + 1f, 0f);
                trackGo.transform.position = new Vector3(5f, bumpyGenV6(5f, 0f) + 1f, 0f);

                ArtInstanceHandle wh = ArtViewFactory.DressAsync(wheelGo, "machine", "chassis_wheel", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                ArtInstanceHandle th = ArtViewFactory.DressAsync(trackGo, "machine", "chassis_track", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                expect(wh != null && th != null && groundMod.ActiveSampler.IsFlat && VehicleGroundModule.HasGlobalExternalHeightSampler,
                    "M4a GenV6 外部采样态就绪（ActiveSampler.IsFlat=true, HasGlobalExternalHeightSampler=true）");

                float maxWheelTravel = 0f;
                float maxWheelAxleDeg = 0f;
                float maxTrackBeltDeform = 0f;
                float maxTrackWheelTravel = 0f;
                double t = 20.0;
                for (int f = 0; f < 40; f++)
                {
                    float z = f * 0.12f;
                    wheelGo.transform.position = new Vector3(1f, bumpyGenV6(1f, z) + 1f, z);
                    trackGo.transform.position = new Vector3(5f, bumpyGenV6(5f, z) + 1f, z);
                    t += FixedDt;
                    PresentationHost.Tick(MakeFrame(t, f + 1));

                    if (locoMod.TryGetDeformationRig(wheelGo.GetInstanceID(), out ChassisDeformationRig wRig))
                    {
                        ChassisDeformTelemetry wt = wRig.Telemetry;
                        maxWheelTravel = Mathf.Max(maxWheelTravel, Mathf.Max(wt.MaxCompressionMeters, wt.MaxExtensionMeters));
                        maxWheelAxleDeg = Mathf.Max(maxWheelAxleDeg, wt.MaxAxleAngleDeg);
                    }
                    if (locoMod.TryGetDeformationRig(trackGo.GetInstanceID(), out ChassisDeformationRig tRig))
                    {
                        ChassisDeformTelemetry tt = tRig.Telemetry;
                        maxTrackBeltDeform = Mathf.Max(maxTrackBeltDeform, tt.MaxTrackBeltDeformMeters);
                        maxTrackWheelTravel = Mathf.Max(maxTrackWheelTravel, Mathf.Max(tt.MaxCompressionMeters, tt.MaxExtensionMeters));
                    }
                }

                expect(maxWheelTravel > 0.01f && maxWheelAxleDeg > 1.0f,
                    $"M4b 外部连续地形下轮式独立悬挂与连杆实时形变激活（travel={maxWheelTravel:F4}m > 0.01, axleDeg={maxWheelAxleDeg:F2}° > 1°）");
                expect(maxTrackBeltDeform > 0.005f && maxTrackWheelTravel > 0.005f,
                    $"M4c 外部连续地形下履带负重轮与带面 4 站波纹实时形变激活（beltDeform={maxTrackBeltDeform:F4}m > 0.005, wheelTravel={maxTrackWheelTravel:F4}m）");
            }
            finally
            {
                ArtViewFactory.Undress(wheelGo);
                ArtViewFactory.Undress(trackGo);
                Object.DestroyImmediate(wheelGo);
                Object.DestroyImmediate(trackGo);
            }
        }

        // ── M5. 六足 18 关节实时 IK 在高程 y=+3.5m 外部斜坡上锁脚贴地 ───────────────────────────

        private static void TestHexapodIkHighSlopeFootPlanting(Action<bool, string> expect)
        {
            ResetTestHost(out _, out _, out _, out LocomotionDriverModule locoMod, out LeggedIkGaitModule ikMod, out _, out _);
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "QA_Hexapod_HighSlope";
            try
            {
                const float baseElev = 3.5f;
                const float slopeK = 0.12f;
                Func<float, float, float> slopeY = (wx, wz) => baseElev + slopeK * wz;
                Vector3 slopeN = new Vector3(0f, 1f, -slopeK).normalized;

                VehicleGroundModule.SetGlobalExternalHeightSampler(slopeY, maxPitchDeg: 26f, maxRollDeg: 22f);
                LeggedIkGaitSystem.SetCustomSurfaceProvider((float wx, float wz, out float h, out float3 n) =>
                {
                    h = slopeY(wx, wz);
                    n = new float3(slopeN.x, slopeN.y, slopeN.z);
                });

                go.transform.position = new Vector3(0f, slopeY(0f, 0f) + 1f, 0f);
                go.transform.rotation = Quaternion.identity;

                ArtInstanceHandle handle = ArtViewFactory.DressAsync(go, "machine", "chassis_legged", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                int ikKey = go.GetInstanceID();
                expect(handle != null && handle.HasActiveArt && LeggedIkGaitSystem.ContainsKey(ikKey) && ikMod.IsOwner,
                    $"M5a 六足 18 关节 IK 已注册且 LeggedIkGaitModule 为主驱动（key={ikKey}）");

                double t = 30.0;
                const float speed = 2.0f;
                for (int f = 0; f < 60; f++)
                {
                    float z = f * speed * FixedDt;
                    go.transform.position = new Vector3(0f, slopeY(0f, z) + 1f, z);
                    locoMod.SetSyntheticSignals(ikKey, new VehicleRigSignals { MoveSpeed = speed, TurnRate = 0f });
                    t += FixedDt;
                    PresentationHost.Tick(MakeFrame(t, f + 1));
                }

                var states = new LeggedIkFootState[LeggedIkGaitSystem.LegCount];
                bool got = LeggedIkGaitSystem.TryGetFootStates(ikKey, states);
                int groundedCount = 0;
                float maxFootTerrainErr = 0f;
                float minGroundedY = float.MaxValue;
                if (got)
                {
                    for (int i = 0; i < states.Length; i++)
                    {
                        if (states[i].Grounded != 0)
                        {
                            groundedCount++;
                            float expectedY = slopeY(states[i].SoleWorldPos.x, states[i].SoleWorldPos.z);
                            maxFootTerrainErr = Mathf.Max(maxFootTerrainErr, Mathf.Abs(states[i].SoleWorldPos.y - expectedY));
                            minGroundedY = Mathf.Min(minGroundedY, states[i].SoleWorldPos.y);
                        }
                    }
                }

                expect(got && groundedCount >= 3 && minGroundedY > 3.0f && maxFootTerrainErr < 0.08f,
                    $"M5b 六足在 y=+3.5m 斜坡步行 60 帧脚掌贴坡不锁 y=0（grounded={groundedCount}/6, minY={minGroundedY:F3}m, maxErr={maxFootTerrainErr:F4}m）");
            }
            finally
            {
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
            }
        }

        // ── M6. 机载炮塔跟踪 / 后坐 / 底盘后坐冲量 + 全库次级功能关节 ────────────────────────────

        private static void TestMountedTurretTrackingRecoilAndSecondaryJoints(Action<bool, string> expect)
        {
            ResetTestHost(out _, out _, out _, out _, out _, out _, out _);
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "QA_Colossus_Turret_Secondary";
            try
            {
                const int chassisKey = 7601;
                go.transform.position = new Vector3(0f, 1f, 0f);
                go.transform.rotation = Quaternion.identity;

                Transform sil = new GameObject("Silhouette").transform;
                sil.SetParent(go.transform, false);
                VehicleRigSystem.Register(chassisKey, go, null, -1, VehicleArchetype.Track, sil, null);
                VehicleRigSystem.SetSyntheticInput(chassisKey, double2.zero, double2.zero, new float2(0f, 1f), false);

                ArtSecondaryJointSystem.ResetStatsForTests();
                ArtInstanceHandle handle = ArtViewFactory.DressAsync(
                    go,
                    "machine",
                    "chassis_colossus",
                    ArtAnchorLayout.UnitCapsule,
                    weaponContentId: "comp_cannon").GetAwaiter().GetResult();

                Transform anchor = handle != null ? handle.transform : null;
                VehicleRigSystem.ReplaceNode(chassisKey, 2, anchor);
                Transform turretYaw = FindDeep(anchor, "j_turret_yaw");
                int tKey = unchecked((int)(0x40000000u | ((uint)go.GetInstanceID() & 0x3FFFFFFFu)));
                bool turretRegistered = TurretRigSystem.IsRegistered(tKey);
                if (turretRegistered)
                {
                    TurretRigSystem.SetChassisBinding(tKey, chassisKey, VehicleArchetype.Track);
                }

                expect(handle != null && handle.HasActiveArt && turretYaw != null && turretRegistered,
                    $"M6a 巨像+重炮装配并自动登记机载炮塔（turretKey={tKey}, registered={turretRegistered}）");

                Quaternion restYawRot = turretYaw != null ? turretYaw.localRotation : Quaternion.identity;
                TurretRigSystem.SetInput(tKey, revision: 1, cycle: 0f, targetYawDeg: 45f, turnRateDeg: 360f, TurretFireArc.Direct, baseYawDeg: 0f);
                TurretRigSystem.TriggerFire(tKey);

                double t = 40.0;
                for (int f = 0; f < 30; f++)
                {
                    t += FixedDt;
                    PresentationHost.Tick(MakeFrame(t, f + 1));
                }

                float yawTurnedDeg = turretYaw != null ? Quaternion.Angle(restYawRot, turretYaw.localRotation) : 0f;
                bool hasSnap = TurretRigSystem.TryGetState(tKey, out TurretRigSnapshot snap);
                expect(hasSnap && yawTurnedDeg > 20f && snap.FireCount >= 1 && snap.LastChassisImpulsePitchDeg > 0f,
                    $"M6b 机载炮塔追踪转向 + 开火后坐 + 底盘冲量生效（turned={yawTurnedDeg:F1}°, fireCount={snap.FireCount}, impulsePitch={snap.LastChassisImpulsePitchDeg:F2}°）");
                expect(ArtSecondaryJointSystem.TotalWriteCount > 0,
                    $"M6c 次级功能关节驱动实时更新（TotalWriteCount={ArtSecondaryJointSystem.TotalWriteCount}, joints={ArtSecondaryJointSystem.TotalJointCount}）");
            }
            finally
            {
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
            }
        }
    }
}
