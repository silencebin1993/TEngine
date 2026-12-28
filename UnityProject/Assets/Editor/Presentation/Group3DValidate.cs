// PL-HUD-01a / PL-HUD-01c / PL-HUD-02 / PL-UI-01 / PL-CAM-04
using BinGames.Presentation;
using GameLogic.View.Presentation;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.EditorTools
{
    /// <summary>子组 3D（世界血条、冷却/叠层/读条、威胁边缘箭头、UI 动效、拍照模式）自检段。</summary>
    public static class Group3DValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void HealthReadout()
        {
            using var hr = new HealthReadoutRenderer();
            hr.BeginFrame();
            hr.SubmitUnit(1, float3.zero, 100f, 100f, false, 0.016f, 5f);
            Expect(hr.VisibleCount == 0, "满血未选中单位不占绘制实例");

            hr.BeginFrame();
            hr.SubmitUnit(1, float3.zero, 70f, 100f, false, 0.016f, 5f);
            Expect(hr.VisibleCount == 1 && hr.LastDrawCalls == 1, "受伤后 1 帧内出现且仅 1 次实例化绘制");
            hr.TryGetVisible(0, out HealthReadoutItem item);
            Expect(Mathf.Abs(item.FillRatio - 0.7f) <= 0.01f, $"血量比例误差 <= 1%（实测={item.FillRatio:F3}）");

            // 模拟死亡当帧移除
            hr.BeginFrame();
            hr.SubmitUnit(1, float3.zero, 0f, 100f, false, 0.016f, 5f);
            Expect(hr.VisibleCount == 0, "单位死亡当帧移除血条");
        }

        public static void UnitGauges()
        {
            using var gr = new UnitGaugeRenderer();
            gr.BeginFrame();
            gr.Submit(1, 10.0, 11.0, 1.0f, 0, 0f); // 冷却 1.0s <= 1.5s 不画冷却环
            Expect(gr.Count == 0, "冷却 <= 1.5s 的快速武器不画冷却环");

            gr.BeginFrame();
            gr.Submit(2, 10.0, 12.0, 4.0f, 2, 0.5f);
            Expect(gr.Count == 1 && gr.TryGet(0, out UnitGaugeEntry e)
                   && e.DrawCooldown && Mathf.Abs(e.CooldownProgress - 0.5f) <= 0.02f && e.StackCount == 2,
                "冷却环进度误差 <= 2% 且叠层点数精确");

            var bars = new ProgressBarPresenter();
            bars.SetProgress(42, 0.6f);
            bars.SetProgress(42, 0.4f); // 不应回退
            Expect(bars.TryGet(42, out float p) && p >= 0.6f, "读条单调不减");
            bars.SetProgress(42, 1.0f);
            Expect(bars.ActiveCount == 0, "读条完成当帧移除");
        }

        public static void ThreatIndicator()
        {
            var tip = new ThreatIndicatorPresenter();
            tip.Compute(new Vector2(1, 0), new Vector3(100, 0, 0), ThreatShapeKind.RaidTriangle, 20f, 2, 1920f, 1080f, false);
            tip.Compute(new Vector2(1, 0.05f), new Vector3(100, 0, 5), ThreatShapeKind.RaidTriangle, 15f, 1, 1920f, 1080f, false); // 同 20° 聚类
            tip.Compute(new Vector2(-1, 0), new Vector3(-20, 0, 0), ThreatShapeKind.BossStar, 5f, 3, 1920f, 1080f, true);
            Expect(tip.Count == 2, $"20° 扇区正确聚类合并（实测={tip.Count}）");
            ThreatIndicatorItem off = tip.Items[0];
            Expect(off.ScreenPos.x >= ThreatIndicatorPresenter.EdgeMarginPx
                   && off.ScreenPos.x <= 1920f - ThreatIndicatorPresenter.EdgeMarginPx,
                "边缘箭头距屏幕边 >= 24px");
            Expect(tip.Items[1].PulseHz >= 3f, "剩余 < 10s 时脉动频率加快");
        }

        public static void UiMotion()
        {
            var el = new VisualElement();
            PresentationAccess.Apply(false, false, false, false, PresentationColorblindMode.Off);
            GameLogic.View.Presentation.UiMotion.PlayOpen(el);
            Expect(el.style.opacity.keyword == StyleKeyword.Null
                   && el.style.scale.keyword == StyleKeyword.Null
                   && el.style.translate.keyword == StyleKeyword.Null,
                "ReducedMotion 开启时首帧直达终值且样式复位为 StyleKeyword.Null");
            PresentationAccess.ResetToDefaults();
            Expect(Mathf.Abs(GameLogic.View.Presentation.UiMotion.SampleCountValue(0f, 100f, 0.5f) - 50f) < 0.01f,
                "数字滚动插值正确");
        }

        public static void PhotoMode()
        {
            var pm = new GameLogic.View.Presentation.PhotoMode();
            Vector3 clamped = pm.ClampCameraPosition(new Vector3(999f, -5f, -999f), 2f);
            Expect(clamped.x <= pm.MaxBounds.x && clamped.z >= pm.MinBounds.z && clamped.y >= 3.5f,
                "拍照模式自由镜头不钻地、不出界");
            bool ok = pm.TrySaveScreenshotPath("pl_test_shot.png", out string path);
            Expect(ok && path.Contains("Screenshots"), $"拍照模式截图路径合法且不落 Assets（{path}）");
            Expect(PromoShots.HeroMoments.Length == 8, "宣传机位清单与 PL-NS-01 8 英雄时刻对齐");
        }
    }
}
