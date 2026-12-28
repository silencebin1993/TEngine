// PL-LOG-02 / PL-LOG-03 → production/design/presentation-track/handoff/PL-LOG-02.md
using BinGames.Presentation;
using GameLogic.Campaign.Economy;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Machine;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 1C（PL-LOG-02 11 态动画 + PL-LOG-03 生命周期手感）自检段。</summary>
    public static class Group1CValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void LogStatus()
        {
            using var anim = new MachineStatusAnimator(1024);
            int enumCount = System.Enum.GetValues(typeof(BuildingStatusKind)).Length;
            Expect(enumCount == MachineStatusAnimator.StatusCount,
                $"BuildingStatusKind 全部 {enumCount} 态均在 MachineStatusAnimator 映射表中有定义");

            int slotWorking = anim.AddOrSet(-1, 0);
            int slotNoPower = anim.AddOrSet(-1, 3);
            for (int i = 0; i < 60; i++) anim.Tick(0.016f, 25f, true);
            anim.TryGetItem(slotWorking, out BuildingAnimItem pausedItem);
            Expect(Mathf.Approximately(pausedItem.RotorAngleRad, 0f), "暂停 60 帧转子角度变化 = 0");

            anim.Tick(0.5f, 25f, false);
            anim.TryGetItem(slotWorking, out BuildingAnimItem a1);
            anim.TryGetItem(slotNoPower, out BuildingAnimItem np1);
            Expect(a1.RotorAngleRad > 1.0f && Mathf.Approximately(np1.LampBrightness, 0f),
                $"运转转子正常推进（{a1.RotorAngleRad:F2} rad）且断电灯灭（{np1.LampBrightness:F2}）");

            // 远景降级
            anim.Tick(0.1f, MachineStatusAnimator.FarLodOrthoThreshold + 5f, false);
            Expect(anim.ActiveRotorCount == 0, "远景超出阈值时活动转子数 = 0");

            // 800 栋稳态 0 GC
            anim.Clear();
            for (int i = 0; i < 800; i++) anim.AddOrSet(-1, i % 11);
            anim.Tick(0.016f, 25f, false);
            bool zero = PresentationValidate.MeasureZeroAlloc(() =>
            {
                for (int i = 0; i < 60; i++) anim.Tick(0.016f, 25f, false);
            }, out string allocDetail);
            Expect(zero, $"MachineStatusAnimator 800 栋稳态 60 帧 0 GC：{allocDetail}");
        }

        public static void LogLifecycle()
        {
            bool prevShake = PresentationAccess.ShakeAllowed;
            bool prevNudge = PresentationAccess.NudgeAllowed;
            try
            {
                PresentationAccess.Apply(false, true, true, true, PresentationColorblindMode.Off);
                BuildingLifecycleView.ResetForSiteEntry();
                // 进区域/读档首帧抑制误播
                BuildingLifecycleView.NotifyPlaced(1, Vector3.zero);
                Expect(BuildingLifecycleView.DropEventCount == 0 && BuildingLifecycleView.ActiveAnimCount == 0,
                    "进区域/读档阶段 0 次误播落地动画");

                BuildingLifecycleView.MarkInitialLoadComplete();
                BuildingLifecycleView.BeginFrame();
                for (int i = 0; i < 20; i++)
                {
                    BuildingLifecycleView.NotifyPlaced(100 + i, new Vector3(i, 0, 0));
                }
                Expect(BuildingLifecycleView.DropEventCount == 20 && BuildingLifecycleView.DustCountLastFrame <= BuildingLifecycleView.MaxDustPerFrame,
                    $"批量放置 20 座触发 20 次落地且单帧尘环 ≤ {BuildingLifecycleView.MaxDustPerFrame}（实测 {BuildingLifecycleView.DustCountLastFrame}）");

                // 落地高度单调降到 0 + 压扁 8%
                BuildingLifecycleView.ResetForSiteEntry();
                BuildingLifecycleView.MarkInitialLoadComplete();
                BuildingLifecycleView.NotifyPlaced(7, Vector3.zero);
                BuildingLifecycleView.Tick(BuildingLifecycleView.DropDuration, false);
                BuildingLifecycleView.TryGetAnim(7, out BuildingLifecycleView.ActiveAnim landed);
                BuildingLifecycleView.Tick(BuildingLifecycleView.BounceDuration * 0.5f, false);
                BuildingLifecycleView.TryGetAnim(7, out BuildingLifecycleView.ActiveAnim squashed);
                Expect(landed.CurrentYOffset <= 0.01f && Mathf.Abs((1f - squashed.CurrentScaleY) - BuildingLifecycleView.SquashAmount) <= 0.015f,
                    $"落地曲线准确：落地 y={landed.CurrentYOffset:F3}，压扁={(1f - squashed.CurrentScaleY):F3}（目标 0.08±0.015）");

                // 暂停冻结
                float elapsedBefore = squashed.Elapsed;
                BuildingLifecycleView.Tick(0.5f, true);
                BuildingLifecycleView.TryGetAnim(7, out BuildingLifecycleView.ActiveAnim stillPaused);
                Expect(Mathf.Approximately(stillPaused.Elapsed, elapsedBefore), "暂停时施工/落地动画冻结");

                // 拆除 0.6s 后归零
                BuildingLifecycleView.ResetForSiteEntry();
                BuildingLifecycleView.MarkInitialLoadComplete();
                BuildingLifecycleView.NotifyDemolished(99, Vector3.zero, 9201);
                BuildingLifecycleView.TryGetAnim(99, out BuildingLifecycleView.ActiveAnim demo);
                Expect(demo.ShardCount >= 4 && demo.ShardCount <= 8, $"拆除碎块数在 4~8 间（实测 {demo.ShardCount}）");
                BuildingLifecycleView.Tick(BuildingLifecycleView.DemolishDuration + 0.05f, false);
                Expect(BuildingLifecycleView.ActiveAnimCount == 0, "拆除 0.6s 后活动动画与残骸归零");

                // 关震屏 → 0 镜头请求
                PresentationAccess.Apply(false, false, false, false, PresentationColorblindMode.Off);
                BuildingLifecycleView.ResetForSiteEntry();
                BuildingLifecycleView.MarkInitialLoadComplete();
                BuildingLifecycleView.NotifyPlaced(55, Vector3.zero);
                Expect(BuildingLifecycleView.NudgeRequestCount == 0, "震屏/轻推关时 0 次镜头请求");
            }
            finally
            {
                BuildingLifecycleView.ResetForSiteEntry();
                PresentationAccess.Apply(false, prevShake, true, prevNudge, PresentationColorblindMode.Off);
            }
        }
    }
}
