// PL-CAM-01 / PL-CAM-03 / PL-HUD-01b / PL-LOG-01c / PL-INF-06
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Narrative;
using GameLogic.View;
using GameLogic.View.Presentation;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 4A（相机手感、镜头序列、伤害数字、信号网数据流、画质档位与滞回）自检段。</summary>
    public static class Group4AValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void CameraFeel()
        {
            var feel = new GameLogic.View.Presentation.CameraFeel();
            feel.Reset(30f);
            for (int i = 0; i < 9; i++) feel.StepZoom(20f, 1f / 60f); // 0.15s
            float ratio = (30f - feel.DisplayOrtho) / (30f - 20f);
            Expect(ratio >= 0.90f && feel.DisplayOrtho >= 19.9f, $"0.15s 内平滑缩放达到 >=90% 且无超调（ratio={ratio:F3}）");

            feel.StepPanInertia(new float2(10f, 0f), true, false, 1f / 60f);
            for (int i = 0; i < 24; i++) feel.StepPanInertia(float2.zero, false, false, 1f / 60f); // 0.4s
            Expect(math.length(feel.PanVelocity) < 0.5f, $"平移惯性 0.4s 内自然停住（vel={math.length(feel.PanVelocity):F3}）");

            feel.SaveBookmark("home", 2, new float2(12.5f, -3.5f), 22f);
            Expect(feel.TryGetBookmark("home", 2, out CameraBookmark bm)
                   && math.distance(bm.Focus, new float2(12.5f, -3.5f)) <= 0.01f
                   && Mathf.Abs(bm.OrthoSize - 22f) <= 0.01f,
                "按地点 4 槽相机书签存取误差 <= 0.01");
            Expect(CameraDirector.PlZoomSmoothHook == null && CameraDirector.PlPanInertiaHook == null,
                "S-38 CameraDirector 钩子默认均为 null");
        }

        public static void CutsceneShots()
        {
            GameLogic.View.Presentation.CutsceneShots.ResetSession();
            GameLogic.View.Presentation.CutsceneShots.Install();
            try
            {
                bool started = GameLogic.View.Presentation.CutsceneShots.TryBeginBossOnce("boss_foundry");
                bool replayBlocked = GameLogic.View.Presentation.CutsceneShots.TryBeginBossOnce("boss_foundry");
                Expect(started && !replayBlocked && GameLogic.View.Presentation.CutsceneShots.IsPlaying, "同首领每局仅播一次登场镜头");
                GameLogic.View.Presentation.CutsceneShots.Skip();
                Expect(!GameLogic.View.Presentation.CutsceneShots.IsPlaying, "Skip 当帧立即结束恢复");

                PresentationAccess.Apply(false, false, false, false, PresentationColorblindMode.Off);
                GameLogic.View.Presentation.CutsceneShots.TryBeginShot(GameLogic.View.Presentation.CutsceneShots.BossIntro);
                Expect(!GameLogic.View.Presentation.CutsceneShots.IsPlaying, "ReducedMotion 开启时首领登场镜头零位移不播放");
                PresentationAccess.ResetToDefaults();
            }
            finally
            {
                GameLogic.View.Presentation.CutsceneShots.Uninstall();
            }
            Expect(CutsceneCamera.PlShotHook == null, "S-39 CutsceneCamera.PlShotHook 卸载后复位为 null");
        }

        public static void DamageNumbers()
        {
            using var dn = new DamageNumberRenderer();
            bool smallRejected = !dn.SubmitDamage(1, float3.zero, 5f, 100f, false);
            Expect(smallRejected, "小于 10% 最大血量的非击杀小伤害不刷屏");

            for (int i = 0; i < 200; i++)
            {
                dn.SubmitDamage(i, new float3(i, 0, 0), 25f, 100f, false);
            }
            Expect(dn.ActiveCount <= DamageNumberRenderer.MaxOnScreen && dn.LastDrawCalls == 1,
                $"200 敌持续受击下同屏数字 <= 12 且单批绘制（active={dn.ActiveCount}）");

            dn.Clear();
            dn.SubmitDamage(99, float3.zero, 20f, 100f, false);
            dn.SubmitDamage(99, float3.zero, 30f, 100f, false);
            Expect(dn.ActiveCount == 1 && dn.TryGet(0, out DamageNumberItem d) && Mathf.Abs(d.Amount - 50f) < 0.01f,
                "同目标 0.4s 窗口累加合并且仅占 1 条");
            dn.Step(DamageNumberRenderer.LifeSeconds + 0.05f);
            Expect(dn.ActiveCount == 0, "0.8s 寿命到期自动移除");
        }

        public static void LogSignalNet()
        {
            var net = new SignalNetView();
            var nodes = new List<(int, bool)> { (-1, true), (0, true), (1, true), (2, false) };
            net.SyncTopology(1, nodes);
            int before = net.RebuildCount;
            for (int i = 0; i < 600; i++) net.SyncTopology(1, nodes);
            Expect(net.EdgeCount == 2 && net.RebuildCount == before, $"边数精确且 Version 不变 600 帧重建=0（edges={net.EdgeCount}）");

            net.BeginBlackout(10.0);
            net.Step(0.05f, 10.05);
            // hop 2（外）应先熄灭，hop 1（内）仍亮
            Expect(net.Edges[1].LitAlpha <= net.Edges[0].LitAlpha, "静默夜熄灭顺序按跳数外先内后单调");
            net.EndBlackout();
            Expect(!net.BlackoutActive && net.Edges[0].LitAlpha >= 0.99f, "EndBlackout 恢复全部连线");
        }

        public static void QualitySwitch()
        {
            PresentationQuality.ResetForTests(QualityTier.High);
            PresentationQuality.SetTier(QualityTier.Medium);
            Expect(PresentationQuality.CurrentTier == QualityTier.Medium && Mathf.Abs(PresentationQuality.TierMultiplier - 0.75f) < 0.01f,
                "手动切档立即生效至 Medium (0.75)");
            PresentationQuality.SetTier(QualityTier.Low);
            Expect(PresentationQuality.CurrentTier == QualityTier.Low && Mathf.Abs(PresentationQuality.TierMultiplier - 0.50f) < 0.01f,
                "手动切档立即生效至 Low (0.50)");
        }

        public static void QualityAutoDowngrade()
        {
            PresentationQuality.ResetForTests(QualityTier.High);
            PresentationQuality.AutoDowngradeEnabled = true;
            // 10s 持续超预算（12ms > 8.33ms）应至多降 2 次（冷却 3s + 持有 3s 防振荡）
            for (int i = 0; i < 100; i++) PresentationQuality.FeedFrameTime(12.0f, 0.1f);
            Expect(PresentationQuality.CurrentTier == QualityTier.Low && PresentationQuality.SwitchCount <= 3,
                $"自动降级滞回不振荡（tier={PresentationQuality.CurrentTier}, switches={PresentationQuality.SwitchCount}）");
            PresentationQuality.ResetForTests(QualityTier.High);
        }
    }
}
