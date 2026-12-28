// PL-CMB-01 / PL-VFX-02 → production/design/presentation-track/handoff/PL-CMB-01.md
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.View.Presentation.Combat;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 1B（PL-CMB-01 立体化单位弹体 + PL-VFX-02 战斗特效追踪器）自检段。</summary>
    public static class Group1BValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void CmbForms()
        {
            FormLibrary.ReleaseAll();
            FormLibrary.EnsureInitialized();
            Expect(FormLibrary.SilhouetteKeys.Length == 38, $"SilhouetteKeys 覆盖 38 个敌军剪影键（实测 {FormLibrary.SilhouetteKeys.Length}）");
            Expect(FormLibrary.Count >= 46, $"FormLibrary 总键数 ≥ 46（实测 {FormLibrary.Count}）");

            int overTri = 0;
            int overHeight = 0;
            for (int i = 0; i < FormLibrary.Count; i++)
            {
                Mesh m = FormLibrary.GetMesh(i);
                if (m == null) { overTri++; continue; }
                int tris = m.triangles.Length / 3;
                if (tris > FormLibrary.MaxTrianglesPerForm) overTri++;
                if (m.bounds.max.y > FormLibrary.MaxHeightMeters + 0.001f) overHeight++;
            }
            Expect(overTri == 0 && overHeight == 0,
                $"FormLibrary 全部形体三角 ≤ {FormLibrary.MaxTrianglesPerForm} 且顶高 ≤ {FormLibrary.MaxHeightMeters}m（超三角={overTri}, 超高={overHeight}）");

            using var renderer = new CombatFormRenderer();
            renderer.SetInstance(new FormInstance
            {
                UnitId = 101,
                FormId = FormLibrary.GetFormId("enm_foundry_step_cannon"),
                Faction = 1,
                Position = new float3(10f, 0f, 5f),
                PrevPosition = new float3(9f, 0f, 5f),
                YawRad = 0f,
                TargetYawRad = Mathf.PI,
                Scale = 1f,
                HealthRatio = 1f,
                MineRadius = 2.5f,
                IsMine = 1,
            });
            renderer.StepAndBuildMatrices(0.1f, 0.5f);
            renderer.TryGetInstance(0, out FormInstance after);
            float yawDelta = Mathf.Abs(after.YawRad);
            float expectedMax = CombatFormRenderer.MaxYawRateRad * 0.1f + 0.01f;
            Expect(renderer.InstanceCount == 1 && yawDelta <= expectedMax && yawDelta > 0.1f,
                $"偏航平滑受 540°/s 限制且正常推进（Δyaw={yawDelta * Mathf.Rad2Deg:F1}°）");
            Expect(Mathf.Abs(renderer.GetMatrix(0).m03 - 9.5f) <= 0.01f,
                $"插值位置与 lerp(prev, cur, alpha) 误差 ≤ 0.01m（x={renderer.GetMatrix(0).m03:F3}）");

            renderer.PushDeathEvent(new CombatFormDeathEvent { UnitId = 101, FormId = 1, Position = new float3(10, 0, 5) });
            var buf = new CombatFormDeathEvent[4];
            int drained = renderer.DrainDeathEvents(buf);
            Expect(drained == 1 && renderer.DeathEventCount == 0, "消失事件环形缓冲正确供 PL-VFX-06 消费");

            var mod = new CombatFormModule();
            mod.OnEnable();
            bool hiddenWhenOn = CombatRenderer.PresentationHideUnits && CombatRenderer.PresentationHideProjectiles;
            mod.OnDisable();
            bool restoredWhenOff = !CombatRenderer.PresentationHideUnits && !CombatRenderer.PresentationHideProjectiles;
            Expect(hiddenWhenOn && restoredWhenOff, "CombatFormModule 开时置隐藏标志、关时复位 false 无残留");

            bool zero = PresentationValidate.MeasureZeroAlloc(() =>
            {
                for (int i = 0; i < 120; i++)
                {
                    renderer.StepAndBuildMatrices(0.016f, 0.5f);
                }
            }, out string allocDetail);
            Expect(zero, $"CombatFormRenderer.StepAndBuildMatrices 120 帧 0 GC：{allocDetail}");
        }

        public static void VfxCombat()
        {
            CombatVfxTracker.Reset();
            bool prevShake = PresentationAccess.ShakeAllowed;
            try
            {
                PresentationAccess.Apply(false, true, true, true, PresentationColorblindMode.Off);
                CombatVfxTracker.BeginStep(0.016f);
                CombatVfxTracker.ObserveProjectile(1, float3.zero, new float3(1, 0, 0), 10f, 0.5f, 1.0f);
                CombatVfxTracker.ObserveProjectile(2, float3.zero, new float3(5, 0, 0), 80f, 1.2f, 1.0f);
                CombatVfxTracker.ObserveProjectile(3, float3.zero, new float3(10, 0, 0), 150f, 2.0f, 0.0f);
                CombatVfxTracker.EndStep();
                Expect(CombatVfxTracker.MuzzleSpawnCount == 3 && CombatVfxTracker.TrackedProjectileCount == 3,
                    $"弹体出生计数精确（muzzle={CombatVfxTracker.MuzzleSpawnCount}, tracked={CombatVfxTracker.TrackedProjectileCount}）");

                // 模拟 id=2 命中消失(remainingLife=1.0)，id=3 寿命耗尽熄灭(remainingLife=0.0)
                CombatVfxTracker.BeginStep(0.016f);
                CombatVfxTracker.ObserveProjectile(1, new float3(1, 0, 0), new float3(2, 0, 0), 10f, 0.5f, 0.9f);
                CombatVfxTracker.EndStep();
                Expect(CombatVfxTracker.ImpactCount == 1 && CombatVfxTracker.TrackedProjectileCount == 1,
                    $"弹体命中做差精确（impacts={CombatVfxTracker.ImpactCount}, remaining={CombatVfxTracker.TrackedProjectileCount}）");

                // 防同点 0.1s 双震与每秒上限 0.3
                bool s1 = CombatVfxTracker.TryConsumeTrauma(Vector3.zero, CombatVfxTier.T3_Siege, 1f, out float t1);
                bool s2 = CombatVfxTracker.TryConsumeTrauma(new Vector3(0.5f, 0f, 0f), CombatVfxTier.T3_Siege, 1f, out _);
                Expect(s1 && !s2 && Mathf.Approximately(t1, 0.12f), $"防同点 0.1s 双震生效（s1={s1}/{t1:F2}, s2={s2}）");

                PresentationAccess.Apply(false, false, true, true, PresentationColorblindMode.Off);
                bool sOff = CombatVfxTracker.TryConsumeTrauma(new Vector3(50, 0, 50), CombatVfxTier.T3_Siege, 1f, out float tOff);
                Expect(!sOff && tOff == 0f, "ScreenShake 关时 PL 震屏注入严格为 0");

                bool zero = PresentationValidate.MeasureZeroAlloc(() =>
                {
                    for (int i = 0; i < 300; i++)
                    {
                        CombatVfxTracker.BeginStep(0.016f);
                        CombatVfxTracker.ObserveProjectile(1, float3.zero, new float3(i * 0.01f, 0, 0), 20f, 0.5f, 1.0f);
                        CombatVfxTracker.EndStep();
                    }
                }, out string allocDetail);
                Expect(zero, $"CombatVfxTracker 300 帧稳态 0 GC：{allocDetail}");
            }
            finally
            {
                CombatVfxTracker.Reset();
                PresentationAccess.Apply(false, prevShake, true, true, PresentationColorblindMode.Off);
            }
        }
    }
}
