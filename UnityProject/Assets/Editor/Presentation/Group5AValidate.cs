// PL-LOOK-01 / PL-MAT-01 / PL-MAT-02 / PL-MAT-04
using BinGames.Presentation;
using GameLogic.View.Presentation;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 5A（观感预设、PBR-lite 色板、受损 2 级、接地阴影）自检段。</summary>
    public static class Group5AValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void LookReadability()
        {
            Expect(LookPresetRegistry.Presets.Length == 3 && LookPresetRegistry.Active.Id == LookPresetRegistry.WarmDustId,
                "3 套观感预设齐全且默认选中 B_WarmDust");
            var dir = new LookDirector();
            dir.ApplyPreset(LookPresetRegistry.ColdAshId);
            Expect(dir.Current.Id == LookPresetRegistry.ColdAshId, "零 GC 切换观感预设立即生效");
            Expect(dir.ClampNightBrightness(0.10f, 0.30f) >= 0.30f, "NightBrightnessFloor 下限保护生效");
            LookPresetRegistry.Select(LookPresetRegistry.WarmDustId);
        }

        public static void MatPalette()
        {
            var p = new ArtInstanceParams { MaxLayers = 9 };
            bool first = p.TryWritePhaseOnce(100, 0.35f);
            bool second = p.TryWritePhaseOnce(100, 0.75f);
            Expect(first && !second && p.PhaseWriteCount == 1 && p.BlockedRewriteCount == 1,
                "_Phase 严格仅允许出生写入一次，重复写入被拦截");
            Expect(p.SetLayerClamped(100, 99) == 0 && p.SetLayerClamped(101, -5) == 0,
                "_PaletteLayer 越界安全钳位至第 0 层");
        }

        public static void MatDamage()
        {
            var d = new DamageTierDriver();
            Expect(!d.WeatheringEnabled, "mat.weathering 默认关闭（严守 D30）");
            Expect(d.Evaluate(1, 1.0f) == 0 && d.Evaluate(1, 0.60f) == 1 && d.Evaluate(1, 0.30f) == 2 && d.Evaluate(1, 0.05f) == 2,
                "受损分级阈值 100/60/30/5% -> 0/1/2/2");

            d.Clear();
            d.Evaluate(2, 0.59f); // 进入 1 级 (write 1)
            for (int i = 0; i < 20; i++)
            {
                d.Evaluate(2, (i % 2 == 0) ? 0.61f : 0.59f); // 5% 迟滞带内抖动
            }
            Expect(d.WriteCount <= 2, $"5% 迟滞防抖生效（20 次边界抖动仅写入={d.WriteCount}）");
        }

        public static void MatContact()
        {
            var cs = new ContactShadowRenderer { Enabled = true };
            cs.Submit(200, 800);
            Expect(cs.LastDrawCalls <= 2, $"接地软阴影 <= 2 次绘制（实测={cs.LastDrawCalls}）");
            cs.Enabled = false;
            cs.Submit(200, 800);
            Expect(cs.LastDrawCalls == 0, "关闭后接地阴影绘制 = 0");
        }
    }
}
