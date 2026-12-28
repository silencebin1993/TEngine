// M4 综合量化自检与离屏对比拍图（无 [MenuItem]）。
using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Feedback;
using GameLogic.View;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Morph;
using GameLogic.View.Presentation.Turret;
using GameLogic.View.Presentation.Vfx;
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
    public static class M4PresentationValidate
    {
        public const string EvidenceDir = "f:/Project/BinGames/production/qa/evidence/art_integration_m4";
        public const int ShotWidth = 1280;
        public const int ShotHeight = 720;
        public const float MagentaMaxRatio = 0.005f;
        public const float BlackMaxRatio = 0.90f;
        public const float OrthoHalfHeightForDiff = 30f;
        public const float MinSilhouetteDiffRatio = 0.25f;
        public const int MinSilhouetteDiffPixels = 60;
        private const float FixedDt = 1f / 60f;
        private const string EffectsDir = "Assets/GameRes/Raw/Effects";

        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        [Serializable]
        private sealed class ShotReport
        {
            public string name;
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
            public int ortho30BeforePx;
            public int ortho30AfterPx;
            public int ortho30DiffPx;
            public float ortho30DiffRatio;
            public bool ortho30Passed;
            public int vfxPrefabsLoaded;
            public int passed;
            public int failed;
            public List<ShotReport> shots = new List<ShotReport>();
        }

        // ── Segment 1: TurretRig ──

        public static void TurretRig()
        {
            Expect(PresentationFeatureRegistry.IsRegistered(PresentationFeatureRegistry.TurretRigId),
                "pl.turretrig 已在 PresentationFeatureRegistry 登记");

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedVeh = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehRigId);
            bool savedTurret = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.TurretRigId);
            bool savedFlash = TurretRigSystem.FlashReduced;

            var turretMod = new TurretRigModule();
            var vehMod = new VehicleRigModule();
            var created = new List<GameObject>();

            try
            {
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.TurretRigId, true);
                PresentationHost.Reconcile();
                TurretRigSystem.FlashReduced = false;
                TurretRigSystem.Clear();
                VehicleRigSystem.Clear();
                TurretRigSystem.ResetFireEventCounter();

                // 1a. 标准层级与偏航插值、三类俯仰、后向 ±90° 下限 0°
                GameObject rigGo = BuildStandardTurret("turret_std", out Transform yawNode, out Transform pitchNode,
                    out Transform barrelL, out Transform barrelR, out Renderer rend);
                created.Add(rigGo);

                const int tKey = 4001;
                TurretRigSystem.Register(tKey, rigGo.transform, TurretFireArc.Direct, 0, VehicleArchetype.Fixed);
                Expect(TurretRigSystem.BarrelCountOf(tKey) == 2 &&
                       TurretRigSystem.TryGetMuzzleWorld(tKey, 0, out _) &&
                       TurretRigSystem.TryGetMuzzleWorld(tKey, 1, out _),
                    $"标准层级解析完成（p_base→p_turret→p_gun→p_barrel_l/r→skt_muzzle*，炮管数={TurretRigSystem.BarrelCountOf(tKey)}）");

                PresentationHost.Register(turretMod);

                // 初始化帧（yaw=0）
                TurretRigSystem.SetInput(tKey, 1, 0f, 0f, 0f, TurretFireArc.Direct, 0f);
                TickHost(turretMod, 0f, 1.0, 1);

                // 目标偏航 180°，TurnRate=0（应默认 720°/s）→ 0.1s 最多转 72°
                TurretRigSystem.SetInput(tKey, 1, 0f, 180f, 0f, TurretFireArc.Direct, 0f);
                TickHost(turretMod, 0.1f, 1.1, 2);
                float yawAfter = TurretRigSystem.YawDegOf(tKey);
                Expect(Mathf.Abs(Mathf.Abs(yawAfter) - 72f) <= 2f,
                    $"默认 720°/s 偏航插值：0.1s 转过 {yawAfter:F2}°（期望 ±72°）");

                // 三类俯仰：直射 3° / 曲射 35° / 对空 60°
                TurretRigSystem.SetInput(tKey, 1, 0f, 0f, 3600f, TurretFireArc.Direct, 0f);
                TickHost(turretMod, 0.1f, 1.2, 3);
                float pDirect = TurretRigSystem.PitchDegOf(tKey);

                TurretRigSystem.SetFireArc(tKey, TurretFireArc.Indirect);
                TickHost(turretMod, 0.05f, 1.25, 4);
                float pIndirect = TurretRigSystem.PitchDegOf(tKey);

                TurretRigSystem.SetFireArc(tKey, TurretFireArc.AntiAir);
                TickHost(turretMod, 0.05f, 1.30, 5);
                float pAntiAir = TurretRigSystem.PitchDegOf(tKey);

                // 后向 ±90° 俯仰下限 0°（负俯仰角在后向必须被钳到 >= 0°）
                TurretRigSystem.SetCustomPitch(tKey, -10f);
                TurretRigSystem.SetInput(tKey, 1, 0f, 180f, 3600f, TurretFireArc.Direct, 0f);
                TickHost(turretMod, 0.1f, 1.40, 6);
                float pRearClamped = TurretRigSystem.PitchDegOf(tKey);
                TurretRigSystem.ClearCustomPitch(tKey);

                Expect(Mathf.Abs(pDirect - 3f) <= 0.1f &&
                       Mathf.Abs(pIndirect - 35f) <= 0.1f &&
                       Mathf.Abs(pAntiAir - 60f) <= 0.1f &&
                       pRearClamped >= -0.01f && pRearClamped <= 0.01f,
                    $"三类俯仰与后向钳位：直射={pDirect:F1}°、曲射={pIndirect:F1}°、对空={pAntiAir:F1}°、后向(-10°→{pRearClamped:F1}°)");

                // 1b. 连开 100 炮交替后坐，精确归零 0 ± 0.001 m 且 TotalFireEventsDetected == 100
                Vector3 baseL = barrelL.localPosition;
                Vector3 baseR = barrelR.localPosition;
                TurretRigSystem.ResetFireEventCounter();
                TurretRigSystem.SetInput(tKey, 1, 0f, 0f, 3600f, TurretFireArc.Direct, 0f);
                TickHost(turretMod, 0.05f, 1.45, 7);

                double simT = 1.45;
                int rev = 2;
                float cycle = 0f;
                int frame = 8;
                bool sawLRecoil = false;
                bool sawRRecoil = false;
                bool sawBothAlternating = false;

                for (int shot = 0; shot < 100; shot++)
                {
                    rev++;
                    cycle += 1f;
                    TurretRigSystem.SetInput(tKey, rev, cycle, 0f, 3600f, TurretFireArc.Direct, 0f);
                    simT += 0.02;
                    TickHost(turretMod, 0.02f, simT, frame++);
                    float offL = TurretRigSystem.BarrelOffsetOf(tKey, 0);
                    float offR = TurretRigSystem.BarrelOffsetOf(tKey, 1);
                    if (offL < -0.04f) sawLRecoil = true;
                    if (offR < -0.04f) sawRRecoil = true;
                    if (shot == 1 && offL < -0.01f && offR < -0.01f) sawBothAlternating = true;

                    // 每炮推进到冲出结束、错开 0.06s 继续下一炮
                    simT += 0.04;
                    TickHost(turretMod, 0.04f, simT, frame++);
                }

                // 充分回位（0.6s > 0.06 + 0.25）
                for (int s = 0; s < 36; s++)
                {
                    simT += FixedDt;
                    TickHost(turretMod, FixedDt, simT, frame++);
                }

                float errL = Vector3.Distance(barrelL.localPosition, baseL);
                float errR = Vector3.Distance(barrelR.localPosition, baseR);
                int fireEvents = TurretRigSystem.TotalFireEventsDetected;
                Expect(fireEvents == 100 && errL <= 0.001f && errR <= 0.001f && sawLRecoil && sawRRecoil,
                    $"连开 100 炮交替后坐：TotalFireEventsDetected={fireEvents}、交替触发=({sawLRecoil},{sawRRecoil},并发={sawBothAlternating})、归零误差 L={errL:E2}m R={errR:E2}m（≤1e-3）");

                // 1c. 受击微抖 ±2° / 0.15s 与共享 MPB 闪白（零材质克隆）
                Material origSharedMat = rend.sharedMaterial;
                int matCountBefore = Resources.FindObjectsOfTypeAll<Material>().Length;
                TurretRigSystem.TriggerHit(tKey, false);
                simT += 0.012;
                TickHost(turretMod, 0.012f, simT, frame++);
                float jitterPeak = Mathf.Abs(TurretRigSystem.JitterDegOf(tKey));
                float flashMid = TurretRigSystem.FlashAlphaOf(tKey);
                bool hasMpb = rend.HasPropertyBlock();
                int matCountDuring = Resources.FindObjectsOfTypeAll<Material>().Length;
                bool sameMatRef = ReferenceEquals(rend.sharedMaterial, origSharedMat);

                for (int s = 0; s < 20; s++)
                {
                    simT += FixedDt;
                    TickHost(turretMod, FixedDt, simT, frame++);
                }
                float jitterAfter = Mathf.Abs(TurretRigSystem.JitterDegOf(tKey));
                float flashAfter = TurretRigSystem.FlashAlphaOf(tKey);

                Expect(jitterPeak > 0.1f && jitterPeak <= 2.01f && jitterAfter <= 0.01f &&
                       flashMid > 0.1f && flashAfter <= 0.01f && hasMpb && sameMatRef &&
                       matCountDuring == matCountBefore,
                    $"受击微抖与闪白 MPB：|jitter|={jitterPeak:F2}°→{jitterAfter:F2}°、flash={flashMid:F2}→{flashAfter:F2}、MPB={hasMpb}、材质实例增量={matCountDuring - matCountBefore}（=0）");

                // 1d. VehicleRigSystem.AddImpulse 后挫系数（轮式 1.0 / 悬浮 1.2 / 履带 0.6）
                float fWheel = TurretRigSystem.GetChassisRecoilFactor(VehicleArchetype.Wheel);
                float fHover = TurretRigSystem.GetChassisRecoilFactor(VehicleArchetype.Hover);
                float fTrack = TurretRigSystem.GetChassisRecoilFactor(VehicleArchetype.Track);

                PresentationHost.Register(vehMod);
                GameObject cWheel = CreateDummyChassis("ch_wheel", created);
                GameObject cHover = CreateDummyChassis("ch_hover", created);
                GameObject cTrack = CreateDummyChassis("ch_track", created);
                VehicleRigSystem.Register(4101, cWheel, null, -1, VehicleArchetype.Wheel, cWheel.transform.GetChild(0), null);
                VehicleRigSystem.Register(4102, cHover, null, -1, VehicleArchetype.Hover, cHover.transform.GetChild(0), null);
                VehicleRigSystem.Register(4103, cTrack, null, -1, VehicleArchetype.Track, cTrack.transform.GetChild(0), null);

                var twGo = BuildStandardTurret("t_wheel", out _, out _, out _, out _, out _); created.Add(twGo);
                var thGo = BuildStandardTurret("t_hover", out _, out _, out _, out _, out _); created.Add(thGo);
                var ttGo = BuildStandardTurret("t_track", out _, out _, out _, out _, out _); created.Add(ttGo);
                TurretRigSystem.Register(4201, twGo.transform, TurretFireArc.Direct, 4101, VehicleArchetype.Wheel);
                TurretRigSystem.Register(4202, thGo.transform, TurretFireArc.Direct, 4102, VehicleArchetype.Hover);
                TurretRigSystem.Register(4203, ttGo.transform, TurretFireArc.Direct, 4103, VehicleArchetype.Track);
                TurretRigSystem.SetInput(4201, 1, 0f, 0f);
                TurretRigSystem.SetInput(4202, 1, 0f, 0f);
                TurretRigSystem.SetInput(4203, 1, 0f, 0f);
                TurretRigSystem.TriggerFire(4201);
                TurretRigSystem.TriggerFire(4202);
                TurretRigSystem.TriggerFire(4203);
                simT += FixedDt;
                TickHost(turretMod, FixedDt, simT, frame++);

                TurretRigSystem.TryGetState(4201, out TurretRigSnapshot swSnap);
                TurretRigSystem.TryGetState(4202, out TurretRigSnapshot shSnap);
                TurretRigSystem.TryGetState(4203, out TurretRigSnapshot stSnap);
                bool impOrderOk = shSnap.LastChassisImpulsePitchDeg > swSnap.LastChassisImpulsePitchDeg &&
                                  swSnap.LastChassisImpulsePitchDeg > stSnap.LastChassisImpulsePitchDeg;
                Expect(Mathf.Abs(fWheel - 1.0f) <= 1e-4f &&
                       Mathf.Abs(fHover - 1.2f) <= 1e-4f &&
                       Mathf.Abs(fTrack - 0.6f) <= 1e-4f && impOrderOk,
                    $"底盘后挫系数：Wheel={fWheel:F2}({swSnap.LastChassisImpulsePitchDeg:F2}°)、Hover={fHover:F2}({shSnap.LastChassisImpulsePitchDeg:F2}°)、Track={fTrack:F2}({stSnap.LastChassisImpulsePitchDeg:F2}°)");

                // 1e. pl.turretrig 关时零写入
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.TurretRigId, false);
                PresentationHost.Reconcile();
                Vector3 savedPosL = barrelL.localPosition;
                Quaternion savedYaw = yawNode.localRotation;
                TurretRigSystem.SetInput(tKey, 999, 99f, 123f, 3600f, TurretFireArc.AntiAir, 0f);
                simT += 0.2;
                PresentationHost.Tick(new PresentationFrame(0.2f, 0.2f, simT, frame++, 0f, false, true, "m4", null, 1f, 1f, simT));
                Expect(yawNode.localRotation == savedYaw && barrelL.localPosition == savedPosL,
                    "pl.turretrig 关闭时零变换写入（偏航与炮管保持不变）");
            }
            finally
            {
                PresentationHost.Unregister(turretMod);
                PresentationHost.Unregister(vehMod);
                TurretRigSystem.Clear();
                VehicleRigSystem.Clear();
                TurretRigSystem.FlashReduced = savedFlash;
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, savedVeh);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.TurretRigId, savedTurret);
                PresentationHost.Reconcile();
                DestroyAll(created);
            }

            // 1f. StateHash 逐位相等
            bool hashOk = PresentationSimHash.CheckOnOff(out string detail, new TurretRigModule());
            Expect(hashOk, "开关 sim 哈希一致（pl.turretrig）：" + detail);
        }

        // ── Segment 2: MorphShowcase ──

        public static void MorphShowcase()
        {
            Expect(PresentationFeatureRegistry.IsRegistered(PresentationFeatureRegistry.MorphId),
                "pl.morph 已在 PresentationFeatureRegistry 登记");

            // 2a. 曲线采样：展开峰值 1.15 ± 0.02 落在 p ∈ [0.75, 0.85]；收起 easeInBack 先涨至 ≈ 1.05 再收至 0
            float expPeak = -1f;
            float expPeakP = -1f;
            for (int i = 0; i <= 1000; i++)
            {
                float p = i / 1000f;
                float s = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandScale(p);
                if (s > expPeak)
                {
                    expPeak = s;
                    expPeakP = p;
                }
            }
            float exp0 = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandScale(0f);
            float exp1 = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandScale(1f);

            float colPeak = -1f;
            float colPeakP = -1f;
            for (int i = 0; i <= 1000; i++)
            {
                float p = i / 1000f;
                float s = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateCollapseScale(p);
                if (s > colPeak)
                {
                    colPeak = s;
                    colPeakP = p;
                }
            }
            float col0 = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateCollapseScale(0f);
            float col1 = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateCollapseScale(1f);

            Expect(Mathf.Abs(expPeak - 1.15f) <= 0.02f && expPeakP >= 0.75f && expPeakP <= 0.85f &&
                   Mathf.Abs(exp0) <= 1e-4f && Mathf.Abs(exp1 - 1f) <= 1e-4f,
                $"展开曲线峰值：{expPeak:F4} @ p={expPeakP:F3}（期望 1.15±0.02 @ [0.75,0.85]；端点 {exp0:F3}→{exp1:F3}）");
            Expect(Mathf.Abs(colPeak - 1.05f) <= 0.02f && colPeakP > 0.05f && colPeakP < 0.7f &&
                   Mathf.Abs(col0 - 1f) <= 1e-4f && Mathf.Abs(col1) <= 1e-4f,
                $"收起 easeInBack 曲线：先涨至 {colPeak:F4} @ p={colPeakP:F3} 再收至 {col1:F3}（期望 ≈1.05 → 0）");

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedMorph = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.MorphId);
            var morphMod = new MorphShowcaseModule();
            try
            {
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.MorphId, true);
                PresentationHost.Register(morphMod);
                GameLogic.View.Presentation.Morph.MorphShowcase.Clear();
                GameLogic.View.Presentation.Morph.MorphShowcase.ResetStatsForTests();
                bool hookedWhenOn = MachineMorphView.PresentationCurve != null && MachineMorphView.PresentationTransitionStarted != null;

                // 2b. 快速接入/离开 10 次无残留对象/粒子
                double now = 10.0;
                for (int i = 0; i < 10; i++)
                {
                    now += 0.05;
                    GameLogic.View.Presentation.Morph.MorphShowcase.NotifyTransition(5001, true, true, now);
                    GameLogic.View.Presentation.Morph.MorphShowcase.EmitLockSparks(5001, Vector3.zero, 14);
                    GameLogic.View.Presentation.Morph.MorphShowcase.Tick(0.10f);

                    now += 0.05;
                    GameLogic.View.Presentation.Morph.MorphShowcase.NotifyTransition(5001, false, false, now);
                    GameLogic.View.Presentation.Morph.MorphShowcase.EmitCollapseSteam(5001, Vector3.zero);
                    GameLogic.View.Presentation.Morph.MorphShowcase.Tick(0.30f);
                }
                int activeAfterSettle = GameLogic.View.Presentation.Morph.MorphShowcase.ActiveParticleCount;
                GameLogic.View.Presentation.Morph.MorphShowcase.Clear();
                int visualsAfterClear = GameLogic.View.Presentation.Morph.MorphShowcase.VisualParticleObjectCount;
                bool uplinkCooled = GameLogic.View.Presentation.Morph.MorphShowcase.UplinkFeedbackCount <= 1;

                Expect(hookedWhenOn && activeAfterSettle == 0 && visualsAfterClear == 0 && uplinkCooled,
                    $"快速接入/离开 10 次无残留：钩子已挂={hookedWhenOn}、归零后活跃粒子={activeAfterSettle}、清理后子物体={visualsAfterClear}、1.5s冷却生效(Uplink触发={GameLogic.View.Presentation.Morph.MorphShowcase.UplinkFeedbackCount})");

                // 2c. 正交半高 30 剪影像素差（无图形设备时跳过像素段，交非 -nographics 拍图硬断言）
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                {
                    Line("  - 跳过正交半高 30 像素剪影差（-nographics 无图形设备；将在 CaptureM4ShotsFromCommandLine 硬断言）");
                }
                else
                {
                    MeasureOrtho30MorphSilhouette(out int beforePx, out int afterPx, out int diffPx, out float diffRatio, null, null);
                    Expect(diffRatio >= MinSilhouetteDiffRatio && diffPx >= MinSilhouetteDiffPixels,
                        $"正交半高 30 形变前后剪影差：before={beforePx}px、after={afterPx}px、diff={diffPx}px（{diffRatio * 100f:F1}%，要求 ≥25% 且 ≥60px）");
                }

                // 2d. pl.morph 关时 MachineMorphView 恢复原 smoothstep（钩子置空）
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.MorphId, false);
                PresentationHost.Reconcile();
                Expect(MachineMorphView.PresentationCurve == null && MachineMorphView.PresentationTransitionStarted == null,
                    "pl.morph 关闭时 MachineMorphView 委托已置空（恢复原 smoothstep）");
            }
            finally
            {
                PresentationHost.Unregister(morphMod);
                GameLogic.View.Presentation.Morph.MorphShowcase.Clear();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.MorphId, savedMorph);
                PresentationHost.Reconcile();
            }

            // 2e. StateHash 逐位相等
            bool hashOk = PresentationSimHash.CheckOnOff(out string detail, new MorphShowcaseModule());
            Expect(hashOk, "开关 sim 哈希一致（pl.morph）：" + detail);
        }

        // ── Segment 3: VfxPool ──

        public static void VfxPool()
        {
            Expect(PresentationFeatureRegistry.IsRegistered(PresentationFeatureRegistry.VfxId),
                "pl.vfx 已在 PresentationFeatureRegistry 登记");

            // 3a. 63 个 Assets/GameRes/Raw/Effects/vfx_* 预制体映射核查
            string[] diskPrefabs = Directory.Exists(EffectsDir)
                ? Directory.GetFiles(EffectsDir, "vfx_*.prefab", SearchOption.AllDirectories)
                : Array.Empty<string>();
            int mappedOk = 0;
            var missingOnDisk = new List<string>();
            var unmappedOnDisk = new List<string>();
            var boundSet = new HashSet<string>(VfxCueBinding.AllPrefabNames, StringComparer.Ordinal);
            var diskSet = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < diskPrefabs.Length; i++)
            {
                string n = Path.GetFileNameWithoutExtension(diskPrefabs[i]);
                diskSet.Add(n);
                if (!boundSet.Contains(n))
                {
                    unmappedOnDisk.Add(n);
                }
            }
            for (int i = 0; i < VfxCueBinding.AllPrefabNames.Length; i++)
            {
                string n = VfxCueBinding.AllPrefabNames[i];
                if (diskSet.Contains(n) && VfxCueBinding.TryGetRecipeId(n, out _))
                {
                    mappedOk++;
                }
                else
                {
                    missingOnDisk.Add(n);
                }
            }
            Expect(diskSet.Count == 63 && VfxCueBinding.AllPrefabNames.Length == 63 &&
                   mappedOk == 63 && missingOnDisk.Count == 0 && unmappedOnDisk.Count == 0,
                $"63 个正式 vfx_* 预制体映射核查：磁盘={diskSet.Count}、映射表={VfxCueBinding.AllPrefabNames.Length}、匹配={mappedOk}、缺失={missingOnDisk.Count}、未映射={unmappedOnDisk.Count}");

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedVfx = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VfxId);
            var vfxMod = new VfxPoolModule();
            try
            {
                VfxCueBinding.Install();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, true);
                PresentationHost.Register(vfxMod);

                // 3b. 单帧注入 2000 混合时刻（含 160 个 P0 <= 256）：活动实例 <= 256，DroppedP0 == 0
                BinGames.Presentation.VfxPool.Clear();
                BinGames.Presentation.VfxPool.ResetStats();
                int p0Injected = 0;
                for (int i = 0; i < 2000; i++)
                {
                    VfxPriority prio;
                    if (i % 13 == 0 && p0Injected < 160)
                    {
                        prio = VfxPriority.P0_AlertBoss;
                        p0Injected++;
                    }
                    else
                    {
                        prio = (VfxPriority)(1 + (i % 3)); // P1/P2/P3
                    }
                    BinGames.Presentation.VfxPool.Spawn(i % 63, prio, new Vector3(i * 0.01f, 0f, 0f), 1f, 5f, false);
                }

                int active2000 = BinGames.Presentation.VfxPool.ActiveCount;
                int droppedP0 = BinGames.Presentation.VfxPool.DroppedP0;
                int activeP0 = BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P0_AlertBoss);
                int overflowP0 = BinGames.Presentation.VfxPool.OverflowP0Count;
                Expect(active2000 <= BinGames.Presentation.VfxPool.MaxActive &&
                       overflowP0 == 0 && droppedP0 == 0 && activeP0 == p0Injected,
                    $"单帧 2000 混合时刻注入：Active={active2000}(≤256)、P0={activeP0}/{p0Injected}、DroppedP0={droppedP0}、OverflowP0={overflowP0}");

                // 3c. 严格淘汰顺序 P3 -> P2 -> P1 步进验证
                BinGames.Presentation.VfxPool.Clear();
                BinGames.Presentation.VfxPool.ResetStats();
                for (int i = 0; i < 2; i++) BinGames.Presentation.VfxPool.Spawn(0, VfxPriority.P3_Ambient, Vector3.zero, 1f, 10f, false);
                for (int i = 0; i < 2; i++) BinGames.Presentation.VfxPool.Spawn(1, VfxPriority.P2_Combat, Vector3.zero, 1f, 10f, false);
                for (int i = 0; i < 2; i++) BinGames.Presentation.VfxPool.Spawn(2, VfxPriority.P1_ReactionFaction, Vector3.zero, 1f, 10f, false);
                for (int i = 0; i < 250; i++) BinGames.Presentation.VfxPool.Spawn(3, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);

                BinGames.Presentation.VfxPool.Spawn(4, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);
                BinGames.Presentation.VfxPool.Spawn(4, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);
                bool step1Ok = BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P3_Ambient) == 0 &&
                               BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P2_Combat) == 2 &&
                               BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P1_ReactionFaction) == 2;

                BinGames.Presentation.VfxPool.Spawn(5, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);
                BinGames.Presentation.VfxPool.Spawn(5, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);
                bool step2Ok = BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P2_Combat) == 0 &&
                               BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P1_ReactionFaction) == 2;

                BinGames.Presentation.VfxPool.Spawn(6, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);
                BinGames.Presentation.VfxPool.Spawn(6, VfxPriority.P0_AlertBoss, Vector3.zero, 1f, 10f, false);
                bool step3Ok = BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P1_ReactionFaction) == 0 &&
                               BinGames.Presentation.VfxPool.GetActiveByPriority(VfxPriority.P0_AlertBoss) == 256 &&
                               BinGames.Presentation.VfxPool.DroppedP0 == 0;

                Expect(step1Ok && step2Ok && step3Ok,
                    $"淘汰顺序严格为 P3→P2→P1：step1(清P3保P2/P1)={step1Ok}、step2(清P2保P1)={step2Ok}、step3(清P1保256P0)={step3Ok}");

                // 3d. 连续 300 帧 0 B GC（含存活推进与半途到期回收）
                BinGames.Presentation.VfxPool.Clear();
                BinGames.Presentation.VfxPool.ResetStats();
                for (int i = 0; i < 256; i++)
                {
                    float dur = (i < 128) ? 2.0f : 20.0f;
                    BinGames.Presentation.VfxPool.Spawn(i % 63, (VfxPriority)(i % 4), Vector3.zero, 1f, dur, false);
                }
                double simT = 50.0;
                bool zeroGc = MeasureZeroAlloc(() =>
                {
                    for (int f = 0; f < 300; f++)
                    {
                        simT += FixedDt;
                        BinGames.Presentation.VfxPool.Tick(FixedDt);
                    }
                }, out string gcDetail);
                Expect(zeroGc, "VfxPool 连续 300 帧零 GC：" + gcDetail);

                // 3e. 降低闪光系数（透明度 ×0.45，幅度 ×0.70）
                BinGames.Presentation.VfxPool.Clear();
                BinGames.Presentation.VfxPool.Spawn(0, VfxPriority.P2_Combat, Vector3.zero, 2.0f, 5.0f, true);
                bool gotSlot = false;
                VfxInstance reducedInst = default;
                for (int s = 0; s < BinGames.Presentation.VfxPool.MaxActive; s++)
                {
                    if (BinGames.Presentation.VfxPool.TryGetSlot(s, out VfxInstance inst))
                    {
                        gotSlot = true;
                        reducedInst = inst;
                        break;
                    }
                }
                VfxCueBinding.ApplyFlashReduction(true, 1f, 1f, out float outA, out float outAmp);
                Expect(gotSlot &&
                       Mathf.Abs(reducedInst.AlphaScale - 0.45f) <= 1e-4f &&
                       Mathf.Abs(reducedInst.AmplitudeScale - 0.70f) <= 1e-4f &&
                       Mathf.Abs(reducedInst.Scale - 1.40f) <= 1e-4f &&
                       Mathf.Abs(outA - 0.45f) <= 1e-4f &&
                       Mathf.Abs(outAmp - 0.70f) <= 1e-4f,
                    $"降低闪光系数：alpha×{reducedInst.AlphaScale:F2}、amp×{reducedInst.AmplitudeScale:F2}、scale(2.0→{reducedInst.Scale:F2})");

                // 3e-2. 真实 63-Prefab 粒子实例化池闭环：Spawn 激活场景 ParticleSystem，验证 TwoColors 预制体无障碍降闪生效，到期 Tick 归零零残留
                BinGames.Presentation.VfxPool.Clear();
                int visHandle = VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P0_AlertBoss, Vector3.zero, 1.5f, 0.25f);
                int muzzleReducedHandle = VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, Vector3.right, 1.0f, 0.25f, flashReducedOverride: true);
                int activeVisualsOnSpawn = VfxCueBinding.ActiveVisualCount;
                bool muzzleCached = VfxCueBinding.GetCachedPrefab("vfx_attack_muzzle") != null;
                bool muzzleAlphaRead = VfxCueBinding.TryInspectActiveVisualAlpha(muzzleReducedHandle, out float muzzleMinA, out float muzzleMaxA);
                bool muzzleFlashApplied = muzzleAlphaRead && muzzleMinA <= 0.46f && muzzleMaxA <= 0.46f && muzzleMinA >= 0.40f;
                for (int f = 0; f < 30; f++)
                {
                    BinGames.Presentation.VfxPool.Tick(FixedDt);
                }
                int activeVisualsAfterExpire = VfxCueBinding.ActiveVisualCount;
                Expect(visHandle > 0 && muzzleReducedHandle > 0 && activeVisualsOnSpawn >= 2 && activeVisualsAfterExpire == 0 && muzzleCached && muzzleFlashApplied,
                    $"VfxPool 真实正式粒子实例化池闭环：Spawn 激活={activeVisualsOnSpawn}(>=2)、缓存同步={muzzleCached}、TwoColors 降闪实测=({muzzleMinA:F2},{muzzleMaxA:F2})≈0.45、到期回收={activeVisualsAfterExpire}(==0)");

                // 3e-3. 真实 FeedbackCues.RaiseAt → HandleLocatedCue → VfxPool 端到端路由闭环
                BinGames.Presentation.VfxPool.Clear();
                int routedBefore = VfxCueBinding.RoutedCueCount;
                FeedbackCues.RaiseAt(FeedbackCueId.WeaponFire, new Vector3(1f, 0f, 2f));
                FeedbackCues.RaiseAt(FeedbackCueId.WorldEventWarning, new Vector3(-2f, 0f, 3f));
                int routedDelta = VfxCueBinding.RoutedCueCount - routedBefore;
                int activeAfterRaise = VfxCueBinding.ActiveVisualCount;
                BinGames.Presentation.VfxPool.Clear();
                Expect(routedDelta == 2 && activeAfterRaise >= 2 && VfxCueBinding.ActiveVisualCount == 0,
                    $"FeedbackCues.RaiseAt → VfxCueBinding 端到端路由：RoutedDelta={routedDelta}、场景粒子激活={activeAfterRaise}、Clear 归零={VfxCueBinding.ActiveVisualCount}");

                // 3f. pl.vfx 关时 OnLocatedCue / IsClaimedByPL 置空
                bool boundOn = FeedbackCues.OnLocatedCue != null && FeedbackVfxPresenter.IsClaimedByPL != null;
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, false);
                PresentationHost.Reconcile();
                bool unboundOff = FeedbackCues.OnLocatedCue == null && FeedbackVfxPresenter.IsClaimedByPL == null;
                Expect(boundOn && unboundOff,
                    $"pl.vfx 开关钩子对账：开时已挂={boundOn}、关时已置空={unboundOff}");
            }
            finally
            {
                PresentationHost.Unregister(vfxMod);
                VfxCueBinding.ResetForTests();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, savedVfx);
                PresentationHost.Reconcile();
            }

            // 3g. StateHash 逐位相等
            bool hashOk = PresentationSimHash.CheckOnOff(out string detail, new VfxPoolModule());
            Expect(hashOk, "开关 sim 哈希一致（pl.vfx）：" + detail);
        }

        // ── Segment 4: BuildingWorkAnim ──

        public static void BuildingWorkAnim()
        {
            Expect(PresentationFeatureRegistry.IsRegistered(PresentationFeatureRegistry.BldAnimId),
                "pl.bldanim 已在 PresentationFeatureRegistry 登记");

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedBld = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.BldAnimId);
            var bldMod = new BuildingWorkAnimModule();
            var created = new List<GameObject>();

            try
            {
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.BldAnimId, true);
                PresentationHost.Reconcile();
                BuildingWorkAnimSystem.Clear();
                BuildingWorkAnimSystem.ResetStatsForTests();
                PresentationHost.Register(bldMod);

                GameObject bld = BuildDemoBuilding("bld_anim_test", out Transform fan, out Transform piston,
                    out Transform door, out Renderer coreRend);
                created.Add(bld);

                int partCount = BuildingWorkAnimSystem.Register("bld_test_1", bld.transform, BuildingWorkState.Powered);
                Expect(partCount == 3 &&
                       BuildingWorkAnimSystem.PartCountOf("bld_test_1", BuildingAnimPartKind.Rotate) == 1 &&
                       BuildingWorkAnimSystem.PartCountOf("bld_test_1", BuildingAnimPartKind.Reciprocate) == 1 &&
                       BuildingWorkAnimSystem.PartCountOf("bld_test_1", BuildingAnimPartKind.Aperture) == 1,
                    $"自动识别旋转/往复/开合件（总数={partCount}：fan/piston/door 各 1）");

                Quaternion rot0 = fan.localRotation;
                Vector3 posPiston0 = piston.localPosition;
                Vector3 posDoor0 = door.localPosition;

                BuildingWorkAnimSystem.SetState("bld_test_1", BuildingWorkState.Running);
                double simT = 2.0;
                for (int f = 0; f < 20; f++)
                {
                    simT += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, f + 1, 0f, false, true, "m4bld", null, 1f, 1f, simT));
                }
                bool rotMoved = Quaternion.Angle(rot0, fan.localRotation) > 5f;
                bool pistonMoved = Vector3.Distance(posPiston0, piston.localPosition) > 0.01f;
                Vector3 posDoorOpen = door.localPosition;
                bool doorOpened = Vector3.Distance(posDoor0, posDoorOpen) > 0.05f;

                BuildingWorkAnimSystem.SetState("bld_test_1", BuildingWorkState.Unpowered);
                for (int f = 0; f < 30; f++)
                {
                    simT += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, 21 + f, 0f, false, true, "m4bld", null, 1f, 1f, simT));
                }
                bool doorClosed = Vector3.Distance(posDoorOpen, door.localPosition) > 0.05f;
                Expect(rotMoved && pistonMoved && doorOpened && doorClosed,
                    $"三类部件动画推进：旋转={rotMoved}、往复={pistonMoved}、开合(开={doorOpened},关={doorClosed})");

                // 切换五档工作状态时 MPB _EmissionColor 变化、零新增克隆材质实例
                Material origMat = coreRend.sharedMaterial;
                int matCountBefore = Resources.FindObjectsOfTypeAll<Material>().Length;
                var mpb = new MaterialPropertyBlock();
                var states = new[]
                {
                    BuildingWorkState.Powered,
                    BuildingWorkState.Running,
                    BuildingWorkState.Brownout,
                    BuildingWorkState.Unpowered,
                    BuildingWorkState.Damaged,
                };
                var colors = new Color[states.Length];
                bool allSameSharedMat = true;
                for (int i = 0; i < states.Length; i++)
                {
                    BuildingWorkAnimSystem.SetState("bld_test_1", states[i]);
                    coreRend.GetPropertyBlock(mpb);
                    colors[i] = mpb.GetColor(EmissionColorId);
                    if (!ReferenceEquals(coreRend.sharedMaterial, origMat))
                    {
                        allSameSharedMat = false;
                    }
                }
                int matCountAfter = Resources.FindObjectsOfTypeAll<Material>().Length;
                bool distinctEmissive = colors[1] != colors[2] && colors[2] != colors[3] && colors[3] != colors[4] && colors[0] != colors[1];
                Expect(distinctEmissive && allSameSharedMat && matCountAfter == matCountBefore && coreRend.HasPropertyBlock(),
                    $"五档状态 MPB 切换无克隆材质：颜色区分={distinctEmissive}、同 sharedMaterial={allSameSharedMat}、材质实例增量={matCountAfter - matCountBefore}（=0）");

                // 正式 3D 建筑 Prefab 真实关节覆盖（旋转皇冠 / 冲压往复 / 护盾花瓣开合）
                var formalChecks = new (string Path, BuildingAnimPartKind Kind)[]
                {
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_reclamation_core_base/bld_player_reclamation_core_base.prefab", BuildingAnimPartKind.Rotate),
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_parts_workshop_base/bld_player_parts_workshop_base.prefab", BuildingAnimPartKind.Reciprocate),
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_shield_generator_base/bld_player_shield_generator_base.prefab", BuildingAnimPartKind.Aperture),
                };
                int formalMatched = 0;
                for (int i = 0; i < formalChecks.Length; i++)
                {
                    GameObject pf = AssetDatabase.LoadAssetAtPath<GameObject>(formalChecks[i].Path);
                    if (pf == null) continue;
                    GameObject inst = Object.Instantiate(pf);
                    created.Add(inst);
                    string k = $"formal_bld_{i}";
                    BuildingWorkAnimSystem.Register(k, inst.transform, BuildingWorkState.Running);
                    if (BuildingWorkAnimSystem.PartCountOf(k, formalChecks[i].Kind) >= 1)
                    {
                        formalMatched++;
                    }
                    BuildingWorkAnimSystem.Unregister(k);
                }
                Expect(formalMatched == formalChecks.Length,
                    $"正式 3D 建筑 Prefab 关节自动识别（皇冠旋转/冲压往复/花瓣开合）：{formalMatched}/{formalChecks.Length}");

                // pl.bldanim 关时零写入
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.BldAnimId, false);
                PresentationHost.Reconcile();
                BuildingWorkAnimSystem.ResetStatsForTests();
                Quaternion rotOff0 = fan.localRotation;
                Vector3 pistonOff0 = piston.localPosition;
                BuildingWorkAnimSystem.SetState("bld_test_1", BuildingWorkState.Running);
                simT += 0.5;
                PresentationHost.Tick(new PresentationFrame(0.5f, 0.5f, simT, 100, 0f, false, true, "m4bld", null, 1f, 1f, simT));
                Expect(BuildingWorkAnimSystem.TotalWriteCount == 0 && fan.localRotation == rotOff0 && piston.localPosition == pistonOff0,
                    $"pl.bldanim 关闭时零写入（TotalWriteCount={BuildingWorkAnimSystem.TotalWriteCount}）");
            }
            finally
            {
                PresentationHost.Unregister(bldMod);
                BuildingWorkAnimSystem.Clear();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.BldAnimId, savedBld);
                PresentationHost.Reconcile();
                DestroyAll(created);
            }

            // StateHash 逐位相等
            bool hashOk = PresentationSimHash.CheckOnOff(out string detail, new BuildingWorkAnimModule());
            Expect(hashOk, "开关 sim 哈希一致（pl.bldanim）：" + detail);
        }

        // ── GPU 离屏对比拍图（去掉 -nographics 运行） ──

        public static void CaptureM4ShotsFromCommandLine()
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
                Debug.LogError("[M4PresentationValidate] CaptureM4Shots requires GPU (remove -nographics).");
                report.failed = 1;
                File.WriteAllText(Path.Combine(EvidenceDir, "report.json"), JsonUtility.ToJson(report, true));
                if (Application.isBatchMode) EditorApplication.Exit(2);
                return;
            }

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedTurret = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.TurretRigId);
            bool savedMorph = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.MorphId);
            bool savedVfx = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VfxId);
            bool savedBld = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.BldAnimId);

            try
            {
                // 1) 正交半高 30 剪影像素差硬断言 + 形变前后对比图（独立存盘不被近景覆盖）
                MeasureOrtho30MorphSilhouette(
                    out int oBefore,
                    out int oAfter,
                    out int oDiff,
                    out float oRatio,
                    Path.Combine(EvidenceDir, "morph_ortho30_before.png"),
                    Path.Combine(EvidenceDir, "morph_ortho30_peak.png"));

                report.ortho30BeforePx = oBefore;
                report.ortho30AfterPx = oAfter;
                report.ortho30DiffPx = oDiff;
                report.ortho30DiffRatio = oRatio;
                report.ortho30Passed = oDiff >= MinSilhouetteDiffPixels && oRatio >= MinSilhouetteDiffRatio;
                if (!report.ortho30Passed)
                {
                    Debug.LogError($"[M4PresentationValidate] Ortho30 silhouette diff FAILED: before={oBefore}, after={oAfter}, diff={oDiff}, ratio={oRatio:P2}");
                    report.failed++;
                }

                // 拍 5 张近景/中景正式截图供人工审图（逐张检查品红/黑帧）
                report.shots.Add(CaptureMorphStage("morph_closeup_before", false, "morph_before.png"));
                report.shots.Add(CaptureMorphStage("morph_closeup_peak", true, "morph_peak.png"));
                report.shots.Add(CaptureTurretDualRecoilShot("turret_dual_recoil", "turret_dual_recoil.png"));
                report.shots.Add(CaptureBuildingWorkStatesShot("building_work_states", "building_work_states.png"));
                report.shots.Add(CaptureVfxShowcaseShot("vfx_showcase", "vfx_showcase.png", out int vfxLoaded));
                report.vfxPrefabsLoaded = vfxLoaded;

                for (int i = 0; i < report.shots.Count; i++)
                {
                    if (report.shots[i].passed) report.passed++;
                    else report.failed++;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[M4PresentationValidate] CaptureM4Shots exception: " + ex);
                report.failed++;
            }
            finally
            {
                TurretRigSystem.Clear();
                BuildingWorkAnimSystem.Clear();
                GameLogic.View.Presentation.Morph.MorphShowcase.Clear();
                MachineMorphView.Clear();
                BinGames.Presentation.VfxPool.Clear();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.TurretRigId, savedTurret);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.MorphId, savedMorph);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, savedVfx);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.BldAnimId, savedBld);
                PresentationHost.Reconcile();
            }

            string reportPath = Path.Combine(EvidenceDir, "report.json");
            File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
            Debug.Log($"[M4PresentationValidate] CaptureM4Shots passed={report.passed} failed={report.failed} ortho30={report.ortho30DiffPx}px ({report.ortho30DiffRatio:P1}) vfxLoaded={report.vfxPrefabsLoaded} report={reportPath}");
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(report.failed == 0 ? 0 : 1);
            }
        }

        // ── Offscreen helpers ──

        private static void MeasureOrtho30MorphSilhouette(
            out int beforePx,
            out int afterPx,
            out int diffPx,
            out float diffRatio,
            string saveBeforePath,
            string saveAfterPath)
        {
            var created = new List<GameObject>();
            RenderTexture rt = null;
            Texture2D texA = null;
            Texture2D texB = null;

            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                rt = new RenderTexture(ShotWidth, ShotHeight, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
                texA = new Texture2D(ShotWidth, ShotHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                texB = new Texture2D(ShotWidth, ShotHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                Color bg = new Color(0f, 0f, 0f, 1f);
                Camera cam = CreateCaptureCamera(bg, OrthoHalfHeightForDiff, 55f, Vector3.zero, created);
                cam.targetTexture = rt;
                cam.aspect = (float)ShotWidth / ShotHeight;

                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.5f);
                CreateSunLight(created);

                GameObject host = CreateFormalMorphHost(created, out Transform[] groups);
                // Warmup GPU 3 frames before reading silhouette pixels
                for (int w = 0; w < 3; w++) cam.Render();
                Color32[] pxBefore = RenderAndRead(cam, rt, texA);

                float peakScale = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandScale(0.80f);
                Vector3 squash = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandSquashStretch(0.80f);
                for (int i = 0; i < groups.Length; i++)
                {
                    if (groups[i] != null)
                    {
                        groups[i].gameObject.SetActive(true);
                        groups[i].localScale = new Vector3(squash.x * peakScale, squash.y * peakScale, squash.z * peakScale);
                    }
                }
                cam.Render();
                Color32[] pxAfter = RenderAndRead(cam, rt, texB);

                if (!string.IsNullOrEmpty(saveBeforePath))
                {
                    File.WriteAllBytes(saveBeforePath, texA.EncodeToPNG());
                }
                if (!string.IsNullOrEmpty(saveAfterPath))
                {
                    File.WriteAllBytes(saveAfterPath, texB.EncodeToPNG());
                }

                beforePx = 0;
                afterPx = 0;
                diffPx = 0;
                for (int i = 0; i < pxBefore.Length; i++)
                {
                    bool aOn = pxBefore[i].r > 12 || pxBefore[i].g > 12 || pxBefore[i].b > 12;
                    bool bOn = pxAfter[i].r > 12 || pxAfter[i].g > 12 || pxAfter[i].b > 12;
                    if (aOn) beforePx++;
                    if (bOn) afterPx++;
                    if (aOn != bOn) diffPx++;
                }
                diffRatio = (float)diffPx / Mathf.Max(1, beforePx);
                cam.targetTexture = null;
                DestroyAll(created);
                MachineMorphView.Clear();
            }
            finally
            {
                if (rt != null) Object.DestroyImmediate(rt);
                if (texA != null) Object.DestroyImmediate(texA);
                if (texB != null) Object.DestroyImmediate(texB);
            }
        }

        private static ShotReport CaptureMorphStage(string name, bool expandedPeak, string fileName)
        {
            var created = new List<GameObject>();
            var shot = new ShotReport { name = name, file = fileName };
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SetupStageLightingAndGround(new Color(0.24f, 0.27f, 0.30f), created);
                Camera cam = CreateCaptureCamera(new Color(0.11f, 0.13f, 0.17f), 2.4f, 38f, new Vector3(0f, 0.85f, 0f), created);
                cam.transform.rotation = Quaternion.Euler(36f, -32f, 0f);
                cam.transform.position = new Vector3(0f, 0.85f, 0f) - cam.transform.forward * 14f;

                GameObject host = CreateFormalMorphHost(created, out Transform[] groups);
                if (expandedPeak)
                {
                    float peakScale = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandScale(0.80f);
                    Vector3 squash = GameLogic.View.Presentation.Morph.MorphShowcase.EvaluateExpandSquashStretch(0.80f);
                    for (int i = 0; i < groups.Length; i++)
                    {
                        if (groups[i] != null)
                        {
                            groups[i].gameObject.SetActive(true);
                            groups[i].localScale = new Vector3(squash.x * peakScale, squash.y * peakScale, squash.z * peakScale);
                        }
                    }

                    // 经真实 VfxCueBinding/VfxPool 管线触发形变接入特效（不再手工 Instantiate）
                    VfxCueBinding.Bind();
                    BinGames.Presentation.VfxPool.Clear();
                    VfxCueBinding.SpawnByPrefab("vfx_signal_uplink", VfxPriority.P1_ReactionFaction, new Vector3(0f, 0.5f, 0f), 1.0f, 1.5f, flashReducedOverride: false);
                    VfxCueBinding.SimulateActiveParticles(0.18f);
                    VfxCueBinding.SpawnByPrefab("vfx_attack_hit", VfxPriority.P2_Combat, new Vector3(0f, 1.25f, 0f), 1.0f, 1.5f, flashReducedOverride: false);
                    VfxCueBinding.SimulateActiveParticles(0.10f);
                }

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                VfxCueBinding.ResetForTests();
                GameLogic.View.Presentation.Morph.MorphShowcase.Clear();
                MachineMorphView.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureTurretDualRecoilShot(string name, string fileName)
        {
            var created = new List<GameObject>();
            var shot = new ShotReport { name = name, file = fileName };
            var turretMod = new TurretRigModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SetupStageLightingAndGround(new Color(0.25f, 0.25f, 0.27f), created);
                Camera cam = CreateCaptureCamera(new Color(0.11f, 0.13f, 0.16f), 2.8f, 34f, new Vector3(0f, 1.0f, 0f), created);
                cam.transform.rotation = Quaternion.Euler(34f, -38f, 0f);
                cam.transform.position = new Vector3(0f, 1.0f, 0f) - cam.transform.forward * 14f;

                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.TurretRigId, true);
                PresentationHost.Reconcile();
                TurretRigSystem.Clear();
                PresentationHost.Register(turretMod);

                // 左侧：正式固定重型炮塔底座 + 正式重炮武器组件（挂载在 skt_weapon）
                GameObject heavyBase = InstantiateFormalPrefab(
                    "Assets/GameRes/Raw/Actor/Machine/tur_player_heavy_base/tur_player_heavy_base.prefab",
                    new Vector3(-1.9f, 0f, 0f), Quaternion.Euler(0f, -90f, 0f), created);
                GameObject heavyCannon = InstantiateFormalPrefab(
                    "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_heavy_cannon_base/mch_player_heavy_cannon_base.prefab",
                    new Vector3(-1.9f, 0.85f, 0f), Quaternion.Euler(0f, -90f, 0f), created);
                if (heavyBase != null && heavyCannon != null)
                {
                    Transform skt = FindDeep(heavyBase.transform, "skt_weapon");
                    if (skt != null)
                    {
                        heavyCannon.transform.SetParent(skt, false);
                        heavyCannon.transform.localPosition = Vector3.zero;
                        heavyCannon.transform.localRotation = Quaternion.identity;
                    }
                    else
                    {
                        heavyCannon.transform.SetParent(heavyBase.transform, true);
                    }
                }

                // 右侧：正式双管炮台 bos_whitetide_homecoming_battery（带 j_turret_yaw / j_turret_pitch / p_barrels / skt_muzzle_l,r）
                GameObject dualBattery = InstantiateFormalPrefab(
                    "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_whitetide_homecoming_battery/bos_whitetide_homecoming_battery.prefab",
                    new Vector3(1.9f, 0f, 0f), Quaternion.Euler(0f, -90f, 0f), created);

                if (heavyCannon != null)
                {
                    TurretRigSystem.Register(8001, heavyCannon.transform, TurretFireArc.Indirect, 0, VehicleArchetype.Fixed);
                    TurretRigSystem.SetInput(8001, 1, 0f, 22f, 720f, TurretFireArc.Indirect, 0f);
                }
                if (dualBattery != null)
                {
                    TurretRigSystem.Register(8002, dualBattery.transform, TurretFireArc.Direct, 0, VehicleArchetype.Fixed);
                    TurretRigSystem.SetInput(8002, 1, 0f, -18f, 720f, TurretFireArc.Direct, 0f);
                }

                TickHost(turretMod, 0.05f, 1.0, 1);
                if (heavyCannon != null) TurretRigSystem.SetInput(8001, 2, 1f, 22f, 720f, TurretFireArc.Indirect, 0f);
                if (dualBattery != null) TurretRigSystem.SetInput(8002, 2, 1f, -18f, 720f, TurretFireArc.Direct, 0f);
                TickHost(turretMod, 0.05f, 1.05, 2);

                // 在真实炮口挂点经 VfxCueBinding/VfxPool 激发现有正式枪口火光特效（不再手工 Instantiate）
                VfxCueBinding.Bind();
                BinGames.Presentation.VfxPool.Clear();
                if (TurretRigSystem.TryGetMuzzleWorld(8001, 0, out Vector3 mPos1))
                {
                    VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, mPos1, 1.0f, 0.8f, flashReducedOverride: false);
                }
                if (TurretRigSystem.TryGetMuzzleWorld(8002, 0, out Vector3 mPos2))
                {
                    VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, mPos2, 1.0f, 0.8f, flashReducedOverride: false);
                }
                VfxCueBinding.SimulateActiveParticles(0.07f);

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                VfxCueBinding.ResetForTests();
                PresentationHost.Unregister(turretMod);
                TurretRigSystem.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureBuildingWorkStatesShot(string name, string fileName)
        {
            var created = new List<GameObject>();
            var shot = new ShotReport { name = name, file = fileName };
            var bldMod = new BuildingWorkAnimModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SetupStageLightingAndGround(new Color(0.22f, 0.24f, 0.26f), created);
                Camera cam = CreateCaptureCamera(new Color(0.09f, 0.11f, 0.14f), 7.6f, 44f, new Vector3(0f, 1.0f, 0f), created);

                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.BldAnimId, true);
                PresentationHost.Reconcile();
                BuildingWorkAnimSystem.Clear();
                PresentationHost.Register(bldMod);

                var specs = new (string Path, BuildingWorkState State)[]
                {
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_reclamation_core_base/bld_player_reclamation_core_base.prefab", BuildingWorkState.Running),
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_basic_generator_base/bld_player_basic_generator_base.prefab", BuildingWorkState.Powered),
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_fuel_generator_base/bld_player_fuel_generator_base.prefab", BuildingWorkState.Brownout),
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_parts_workshop_base/bld_player_parts_workshop_base.prefab", BuildingWorkState.Unpowered),
                    ("Assets/GameRes/Raw/Actor/Building/bld_player_shield_generator_base/bld_player_shield_generator_base.prefab", BuildingWorkState.Damaged),
                };
                for (int i = 0; i < specs.Length; i++)
                {
                    float x = (i - 2) * 5.2f + 0.6f;
                    GameObject bld = InstantiateFormalPrefab(specs[i].Path, new Vector3(x, 0f, 0f), Quaternion.Euler(0f, -90f, 0f), created);
                    if (bld != null)
                    {
                        BuildingWorkAnimSystem.Register($"cap_{i}", bld.transform, specs[i].State);
                    }
                }

                double simT = 1.0;
                for (int f = 0; f < 30; f++)
                {
                    simT += FixedDt;
                    PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, f + 1, 0f, false, true, "m4cap", null, 1f, 1f, simT));
                }

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                PresentationHost.Unregister(bldMod);
                BuildingWorkAnimSystem.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureVfxShowcaseShot(string name, string fileName, out int loadedCount)
        {
            var created = new List<GameObject>();
            var shot = new ShotReport { name = name, file = fileName };
            loadedCount = 0;

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedVfx = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VfxId);
            var vfxMod = new VfxPoolModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SetupStageLightingAndGround(new Color(0.18f, 0.20f, 0.23f), created);
                Camera cam = CreateCaptureCamera(new Color(0.06f, 0.08f, 0.11f), 6.2f, 44f, new Vector3(0f, 0.8f, 0f), created);

                // 走真实运行时 FeedbackCues.RaiseAt → VfxCueBinding.HandleLocatedCue → VfxPool 对象池全链路，严禁绕过 Cue/池直接 Instantiate
                VfxCueBinding.ResetForTests();
                VfxCueBinding.Install();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, true);
                PresentationHost.Reconcile();
                PresentationHost.Register(vfxMod);
                BinGames.Presentation.VfxPool.Clear();
                BinGames.Presentation.VfxPool.ResetStats();

                // 5 组正式 FeedbackCueId 配对应正式 3D 载体上下文（按 SimTime 从大到小错峰经 FeedbackCues.RaiseAt 触发，再推进统一时钟至各自峰值帧）
                var showcaseCues = new (FeedbackCueId Cue, string ContextPrefab, Vector3 Pos, Vector3 VfxOffset, float SimTime)[]
                {
                    // WorldEventWarning -> vfx_warning_ground (duration 1.1s, rateOverTime 脉冲在 ~0.88s 呈现清晰双红预警环)
                    (FeedbackCueId.WorldEventWarning, "Assets/GameRes/Raw/Actor/Building/bld_player_parts_workshop_base/bld_player_parts_workshop_base.prefab", new Vector3(3.6f, 0f, 1.0f), new Vector3(0f, 0.14f, -2.35f), 0.88f),
                    // Takeover -> vfx_signal_uplink (duration 0.7s)
                    (FeedbackCueId.Takeover, "Assets/GameRes/Raw/Actor/Machine/mch_player_hover_base/mch_player_hover_base.prefab", new Vector3(7.4f, 0f, -0.1f), new Vector3(0f, 1.05f, 0f), 0.26f),
                    // ReactionMeltOverload -> vfx_reaction_molten_overload (duration 0.55s)
                    (FeedbackCueId.ReactionMeltOverload, "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab", new Vector3(0f, 0f, -0.2f), new Vector3(0f, 0.75f, 0f), 0.24f),
                    // EnemyDestroyed -> vfx_attack_explosion (duration 0.5s)
                    (FeedbackCueId.EnemyDestroyed, "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_step_cannon_base/enm_foundry_step_cannon_base.prefab", new Vector3(-3.3f, 0f, 0.3f), new Vector3(0f, 0.0f, 0f), 0.18f),
                    // WeaponFire -> vfx_attack_muzzle (duration 0.18s)
                    (FeedbackCueId.WeaponFire, "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab", new Vector3(-6.6f, 0f, 0f), new Vector3(0f, 0.0f, 0.85f), 0.08f),
                };

                for (int i = 0; i < showcaseCues.Length; i++)
                {
                    var spec = showcaseCues[i];
                    InstantiateFormalPrefab(spec.ContextPrefab, spec.Pos, Quaternion.Euler(0f, -90f, 0f), created);
                }

                // 模拟真实运行期先后触发：高 SimTime 先经 FeedbackCues.RaiseAt 路由，逐步推进统一时钟直到最后一组达到各自目标展示时刻
                int routedStart = VfxCueBinding.RoutedCueCount;
                float cursor = showcaseCues[0].SimTime;
                double simT = 10.0;
                int frame = 1;
                for (int i = 0; i < showcaseCues.Length; i++)
                {
                    var spec = showcaseCues[i];
                    FeedbackCues.RaiseAt(spec.Cue, spec.Pos + spec.VfxOffset);

                    float nextTarget = (i + 1 < showcaseCues.Length) ? showcaseCues[i + 1].SimTime : 0f;
                    float stepSpan = Mathf.Max(0f, cursor - nextTarget);
                    if (stepSpan > 1e-4f)
                    {
                        int steps = Mathf.Max(1, Mathf.CeilToInt(stepSpan / FixedDt));
                        float dt = stepSpan / steps;
                        for (int s = 0; s < steps; s++)
                        {
                            simT += dt;
                            PresentationHost.Tick(new PresentationFrame(dt, dt, simT, frame++, 0f, false, true, "m4vfx", null, 1f, 1f, simT));
                            VfxCueBinding.SimulateActiveParticles(dt);
                        }
                    }
                    cursor = nextTarget;
                }

                int routedNow = VfxCueBinding.RoutedCueCount - routedStart;
                loadedCount = VfxCueBinding.ActiveVisualCount;
                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot);
                if (!VfxCueBinding.IsBound || routedNow < showcaseCues.Length || loadedCount < showcaseCues.Length || BinGames.Presentation.VfxPool.ActiveCount < showcaseCues.Length)
                {
                    shot.passed = false;
                    shot.error = $"VfxPool 运行时管线校验未达标：bound={VfxCueBinding.IsBound}, routed={routedNow}/{showcaseCues.Length}, activeVisuals={loadedCount}/{showcaseCues.Length}, poolActive={BinGames.Presentation.VfxPool.ActiveCount}";
                }
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                PresentationHost.Unregister(vfxMod);
                VfxCueBinding.ResetForTests();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, savedVfx);
                PresentationHost.Reconcile();
                DestroyAll(created);
            }
            return shot;
        }

        private static GameObject CreateFormalMorphHost(List<GameObject> created, out Transform[] groups)
        {
            // 采用正式轮式底盘 mch_player_wheeled_base，全部武器与模块严格 0 偏移贴合正式挂点（skt_weapon / skt_mod_l / skt_mod_r / skt_func_l / skt_func_r），绝不浮空脱节
            GameObject host = InstantiateFormalPrefab(
                "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab",
                Vector3.zero, Quaternion.Euler(0f, -90f, 0f), created);
            if (host == null)
            {
                return CreateMorphHost(created, out groups);
            }

            groups = new Transform[3];
            var groupSockets = new (string GroupName, string[] Sockets, string[] Prefabs)[]
            {
                ("MorphGroup_Weapon",
                    new[] { "skt_weapon" },
                    new[] { "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_heritage_howitzer_base/mch_player_heritage_howitzer_base.prefab" }),
                ("MorphGroup_ArmorWings",
                    new[] { "skt_mod_l", "skt_mod_r" },
                    new[]
                    {
                        "Assets/GameRes/Raw/Actor/Machine/Modules/mch_player_module_cooling_fin_base/mch_player_module_cooling_fin_base.prefab",
                        "Assets/GameRes/Raw/Actor/Machine/Modules/mch_player_module_cooling_fin_base/mch_player_module_cooling_fin_base.prefab",
                    }),
                ("MorphGroup_FuncAux",
                    new[] { "skt_func_l", "skt_func_r" },
                    new[]
                    {
                        "Assets/GameRes/Raw/Actor/Machine/Modules/mch_player_module_fin_crown_base/mch_player_module_fin_crown_base.prefab",
                        "Assets/GameRes/Raw/Actor/Machine/Modules/mch_player_module_fin_crown_base/mch_player_module_fin_crown_base.prefab",
                    }),
            };

            for (int g = 0; g < groupSockets.Length; g++)
            {
                var spec = groupSockets[g];
                var gGo = new GameObject(spec.GroupName);
                gGo.transform.SetParent(host.transform, false);
                gGo.transform.localPosition = Vector3.zero;
                gGo.transform.localRotation = Quaternion.identity;
                gGo.transform.localScale = Vector3.one;
                gGo.SetActive(false);

                for (int s = 0; s < spec.Sockets.Length; s++)
                {
                    Transform socket = FindDeep(host.transform, spec.Sockets[s]);
                    GameObject partPf = AssetDatabase.LoadAssetAtPath<GameObject>(spec.Prefabs[s]);
                    if (partPf == null) continue;

                    GameObject inst = Object.Instantiate(partPf, gGo.transform, false);
                    if (socket != null)
                    {
                        inst.transform.position = socket.position;
                        inst.transform.rotation = socket.rotation;
                    }
                    inst.transform.localScale = Vector3.one;
                    StripColliders(inst);
                }
                groups[g] = gGo.transform;
            }
            return host;
        }

        private static GameObject InstantiateFormalPrefab(string assetPath, Vector3 pos, Quaternion rot, List<GameObject> created)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (prefab == null)
            {
                return null;
            }
            GameObject inst = Object.Instantiate(prefab, pos, rot);
            StripColliders(inst);
            created.Add(inst);
            return inst;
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

        private static void StripColliders(GameObject root)
        {
            Collider[] cols = root.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < cols.Length; i++)
            {
                if (cols[i] != null) Object.DestroyImmediate(cols[i]);
            }
        }

        // ── Scene & Rig Builders ──

        private static GameObject CreateMorphHost(List<GameObject> created, out Transform[] groups)
        {
            var host = GameObject.CreatePrimitive(PrimitiveType.Cube);
            host.name = "MorphTestUnit";
            host.transform.position = new Vector3(0f, 1.0f, 0f);
            host.transform.localScale = new Vector3(1.2f, 0.8f, 1.5f);
            host.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.45f, 0.52f, 0.60f));
            created.Add(host);

            groups = new Transform[3];
            MachineMorphView.BuildRig(host.transform, ComponentCatalog.CompCannonId, ComponentCatalog.FuncMarkerId, out _, groups);
            return host;
        }

        private static GameObject BuildStandardTurret(
            string name,
            out Transform yawNode,
            out Transform pitchNode,
            out Transform barrelL,
            out Transform barrelR,
            out Renderer mainRend)
        {
            var root = new GameObject(name);
            var baseGo = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            baseGo.name = "p_base";
            baseGo.transform.SetParent(root.transform, false);
            baseGo.transform.localPosition = new Vector3(0f, 0.25f, 0f);
            baseGo.transform.localScale = new Vector3(1.3f, 0.25f, 1.3f);
            baseGo.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.32f, 0.36f, 0.40f));

            var turretGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            turretGo.name = "p_turret";
            turretGo.transform.SetParent(baseGo.transform, false);
            turretGo.transform.localPosition = new Vector3(0f, 1.8f, 0f);
            turretGo.transform.localScale = new Vector3(0.85f, 1.8f, 1.0f);
            mainRend = turretGo.GetComponent<MeshRenderer>();
            mainRend.sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.55f, 0.62f, 0.68f));
            yawNode = turretGo.transform;

            var gunGo = new GameObject("p_gun");
            gunGo.transform.SetParent(turretGo.transform, false);
            gunGo.transform.localPosition = new Vector3(0f, 0.1f, 0.5f);
            pitchNode = gunGo.transform;

            barrelL = CreateBarrel(gunGo.transform, "p_barrel_l", "skt_muzzle_l", -0.26f);
            barrelR = CreateBarrel(gunGo.transform, "p_barrel_r", "skt_muzzle_r", 0.26f);
            return root;
        }

        private static Transform CreateBarrel(Transform parent, string name, string muzzleName, float x)
        {
            var bGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            bGo.name = name;
            bGo.transform.SetParent(parent, false);
            bGo.transform.localPosition = new Vector3(x, 0f, 0.65f);
            bGo.transform.localScale = new Vector3(0.16f, 0.16f, 1.3f);
            bGo.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.24f, 0.27f, 0.31f));

            var muzzle = new GameObject(muzzleName);
            muzzle.transform.SetParent(bGo.transform, false);
            muzzle.transform.localPosition = new Vector3(0f, 0f, 0.55f);
            return bGo.transform;
        }

        private static GameObject BuildDemoBuilding(
            string name,
            out Transform fan,
            out Transform piston,
            out Transform door,
            out Renderer coreRend)
        {
            var root = new GameObject(name);
            var body = GameObject.CreatePrimitive(PrimitiveType.Cube);
            body.name = "p_hull";
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.9f, 0f);
            body.transform.localScale = new Vector3(2.0f, 1.8f, 2.0f);
            body.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.36f, 0.41f, 0.46f));

            var fanGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            fanGo.name = "j_fan_rotor";
            fanGo.transform.SetParent(root.transform, false);
            fanGo.transform.localPosition = new Vector3(0f, 1.95f, 0f);
            fanGo.transform.localScale = new Vector3(1.5f, 0.14f, 0.32f);
            fanGo.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.75f, 0.78f, 0.82f));
            fan = fanGo.transform;

            var pistonGo = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pistonGo.name = "j_piston_stamp";
            pistonGo.transform.SetParent(root.transform, false);
            pistonGo.transform.localPosition = new Vector3(-0.75f, 1.45f, 0.55f);
            pistonGo.transform.localScale = new Vector3(0.35f, 0.45f, 0.35f);
            pistonGo.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.82f, 0.64f, 0.24f));
            piston = pistonGo.transform;

            var doorGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            doorGo.name = "j_door_hatch";
            doorGo.transform.SetParent(root.transform, false);
            doorGo.transform.localPosition = new Vector3(0f, 0.55f, 1.04f);
            doorGo.transform.localScale = new Vector3(0.95f, 0.9f, 0.12f);
            doorGo.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.28f, 0.32f, 0.36f));
            door = doorGo.transform;

            var coreGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            coreGo.name = "glow_core_indicator";
            coreGo.transform.SetParent(root.transform, false);
            coreGo.transform.localPosition = new Vector3(0.65f, 1.55f, 0.65f);
            coreGo.transform.localScale = new Vector3(0.55f, 0.55f, 0.55f);
            coreRend = coreGo.GetComponent<MeshRenderer>();
            coreRend.sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.35f, 0.85f, 0.95f));
            return root;
        }

        private static GameObject CreateDummyChassis(string name, List<GameObject> created)
        {
            var root = new GameObject(name);
            var hull = new GameObject("p_hull");
            hull.transform.SetParent(root.transform, false);
            created.Add(root);
            return root;
        }

        private static void CreateSunLight(List<GameObject> created)
        {
            var sunGo = new GameObject("Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.6f;
            sun.color = new Color(1f, 0.96f, 0.9f);
            sunGo.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
            sun.shadows = LightShadows.Soft;
            created.Add(sunGo);
        }

        private static void SetupStageLightingAndGround(Color groundColor, List<GameObject> created)
        {
            CreateSunLight(created);
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.36f, 0.40f, 0.46f);
            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(4f, 1f, 4f);
            ground.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, groundColor);
            created.Add(ground);
        }

        private static Camera CreateCaptureCamera(Color bg, float orthoSize, float pitchDeg, Vector3 target, List<GameObject> created)
        {
            var camGo = new GameObject("CaptureCamera");
            var cam = camGo.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = orthoSize;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 120f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = bg;
            cam.transform.rotation = Quaternion.Euler(pitchDeg, 0f, 0f);
            cam.transform.position = target - cam.transform.forward * 28f;
            created.Add(camGo);
            return cam;
        }

        private static Color32[] RenderAndRead(Camera cam, RenderTexture rt, Texture2D tex)
        {
            cam.Render();
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, ShotWidth, ShotHeight), 0, 0);
            tex.Apply();
            RenderTexture.active = prev;
            return tex.GetPixels32();
        }

        private static void RenderShotAndCheck(Camera cam, string outPath, ShotReport shot)
        {
            RenderTexture rt = new RenderTexture(ShotWidth, ShotHeight, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
            Texture2D tex = new Texture2D(ShotWidth, ShotHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
            try
            {
                cam.targetTexture = rt;
                cam.aspect = (float)ShotWidth / ShotHeight;
                // GPU Warmup: 预渲染 3 帧确保 Unity 6 URP 材质 CBuffer 与 2K 贴图就绪
                for (int w = 0; w < 3; w++)
                {
                    cam.Render();
                }
                Color32[] px = RenderAndRead(cam, rt, tex);
                cam.targetTexture = null;

                int magenta = 0;
                int black = 0;
                for (int i = 0; i < px.Length; i++)
                {
                    Color32 c = px[i];
                    if (c.r > 200 && c.b > 200 && c.g < 60) magenta++;
                    if (c.r < 6 && c.g < 6 && c.b < 6) black++;
                }
                shot.magentaRatio = (float)magenta / px.Length;
                shot.blackRatio = (float)black / px.Length;
                shot.passed = shot.magentaRatio < MagentaMaxRatio && shot.blackRatio < BlackMaxRatio;
                File.WriteAllBytes(outPath, tex.EncodeToPNG());
            }
            finally
            {
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(tex);
            }
        }

        private static void TickHost(TurretRigModule mod, float dt, double simTime, int frameIndex)
        {
            PresentationHost.Tick(new PresentationFrame(dt, dt, simTime, frameIndex, 0f, false, true, "m4", null, 1f, 1f, simTime));
        }

        private static void DestroyAll(List<GameObject> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null)
                {
                    Object.DestroyImmediate(list[i]);
                }
            }
            list.Clear();
        }
    }
}
