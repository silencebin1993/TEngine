// PL-ATM-01 / PL-ATM-02 / PL-NIGHT-01 / PL-FAC-01 / PL-MENU-01
using BinGames.Presentation;
using GameLogic.UI;
using GameLogic.View;
using GameLogic.View.Presentation;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 5C（天空昼夜、天气、静默夜假灯、阵营语言、主菜单小景）自检段。</summary>
    public static class Group5CValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void AtmDay()
        {
            var atm = new AtmosphereDirector();
            float noon = atm.ComputeSunElevationDeg(12f);
            float night = atm.ComputeSunElevationDeg(22f);
            Expect(Mathf.Abs(noon - 60f) <= 0.5f && night < 0f, $"正午仰角≈60° 且入夜 <0°（noon={noon:F1}, night={night:F1}）");
            Expect(atm.ComputeBrightness(0.05f, 0.30f) >= 0.30f, "NightBrightnessFloor 下限保护生效");
        }

        public static void AtmWeather()
        {
            var wx = new WeatherFxDirector();
            wx.Reset();
            wx.Step("acid_rain", 1f, 0f, true, 1f, true);
            Expect(wx.ActiveParticles == 0 && wx.Wetness == 0f, "WeatherFx=0 时 0 粒子且湿润度不涨");
            wx.Step("acid_rain", 1f, 1f, false, 1f, true);
            Expect(wx.ActiveParticles == 0, "未观察家园时 0 粒子发射");

            PresentationAccess.Apply(true, true, true, true, PresentationColorblindMode.Off);
            wx.Step("acid_rain", 1f, 1f, true, 8.5f, true);
            Expect(wx.Wetness > 0f && wx.ActiveParticles <= WeatherFxDirector.HardParticleCap && wx.LastLightningIntensity <= 0.30f,
                $"酸雨夜湿润累积、粒子<=上限、降低闪光下闪电<=30%（wet={wx.Wetness:F2}, flash={wx.LastLightningIntensity:F2}）");
            PresentationAccess.ResetToDefaults();

            wx.Step("cold_snap", 1f, 1f, true, 10f, false);
            Expect(wx.Frost > 0f, $"寒潮白霜累积（frost={wx.Frost:F2}）");
            wx.Reset();
            Expect(!WeatherView.SuppressParticles, "S-42 WeatherView.SuppressParticles 默认 false");
        }

        public static void NightLights()
        {
            var nl = new NightLightsView();
            nl.Evaluate(false, 100, 10, 1f, out float emDay);
            Expect(nl.LightPoolCount == 0 && nl.LastDrawCalls == 0, "白天 0 光斑、0 绘制");
            nl.Evaluate(true, 100, 10, 0.2f, out float emNightDim);
            nl.Evaluate(true, 100, 10, 1.0f, out float emNightFull);
            Expect(nl.LightPoolCount == 110 && nl.LastDrawCalls <= 2 && Mathf.Abs(emNightDim - emNightFull) < 1e-4f,
                "入夜光斑数=工作建筑+存活炮塔、<=2 批且发光不受 DimFactor 压暗");
            float sPeak = nl.ComputeIdleSweepAngleDeg(1.5f); // 1/4 of 6s period
            Expect(Mathf.Abs(Mathf.Abs(sPeak) - NightLightsView.IdleSweepHalfDeg) <= 1f, "探照灯 6s 周期 ±40° 扫角正确");
        }

        public static void FacLanguage()
        {
            string[] req = { "player", "silent", "foundry", "clarity", "overclock", "fleet", "neutral" };
            bool allFound = true;
            foreach (string id in req)
            {
                if (!FactionLanguage.TryGet(id, out _)) allFound = false;
            }
            Expect(allFound, "全部 5 敌方阵营 + 玩家 + 中立定义齐全");

            FactionLanguage.TryGet("player", out FactionLanguageDef player);
            FactionLanguage.TryGet("fleet", out FactionLanguageDef fleet);
            float hueDiff = FactionLanguage.HueDistanceDeg(player.Glow, fleet.Glow);
            Expect(hueDiff >= 60f, $"白潮发光色相与玩家 #36D6E7 相差 >= 60°（实测={hueDiff:F1}°）");
        }

        public static void MenuDiorama()
        {
            GameLogic.View.Presentation.MenuDiorama.NotifyClosed();
            for (int i = 0; i < 10; i++)
            {
                GameLogic.View.Presentation.MenuDiorama.NotifyOpened();
                GameLogic.View.Presentation.MenuDiorama.NotifyClosed();
            }
            Expect(!GameLogic.View.Presentation.MenuDiorama.IsActive && GameLogic.View.Presentation.MenuDiorama.ActiveCount == 0,
                "主菜单小景反复开关 10 次无泄漏残留");

            GameLogic.View.Presentation.MenuDiorama.NotifyOpened();
            PresentationAccess.Apply(false, false, false, false, PresentationColorblindMode.Off);
            GameLogic.View.Presentation.MenuDiorama.Step(10f);
            float angleReduced = GameLogic.View.Presentation.MenuDiorama.OrbitAngleDeg;
            PresentationAccess.ResetToDefaults();
            GameLogic.View.Presentation.MenuDiorama.Step(10f);
            float angleNormal = GameLogic.View.Presentation.MenuDiorama.OrbitAngleDeg;
            GameLogic.View.Presentation.MenuDiorama.NotifyClosed();

            Expect(angleReduced == 0f && Mathf.Abs(angleNormal - 6f) < 0.01f,
                $"ReducedMotion 静止、正常 0.6°/s 环绕（reduced={angleReduced:F1}, normal={angleNormal:F1}）");
            Expect(!MainMenuUI.PlDioramaTransparentBackdrop, "S-43 MainMenuUI.PlDioramaTransparentBackdrop 默认 false");
        }
    }
}
