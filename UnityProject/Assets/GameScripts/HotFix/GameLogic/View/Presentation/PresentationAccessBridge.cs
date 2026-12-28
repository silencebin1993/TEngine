// PL-INF-08 → production/design/presentation-track/handoff/PL-INF-08.md
using BinGames.Presentation;
using GameLogic.Settings;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-INF-08 热更层 → AOT 可访问性桥接（每帧 5 个静态属性 O(1)，零 GC，仅变化时推送）。
    /// PL 源码中仅允许本类直接读取 GameSettings 的 5 个可访问性开关。
    /// </summary>
    public static class PresentationAccessBridge
    {
        private static int _lastSettingsRevision = -1;

        public static void Sync()
        {
            int rev = GameSettings.Revision;
            if (rev == _lastSettingsRevision)
            {
                return;
            }
            _lastSettingsRevision = rev;
            ForceSync();
        }

        public static void ForceSync()
        {
            _lastSettingsRevision = GameSettings.Revision;
            var mode = GameSettings.ColorblindMode switch
            {
                ColorblindMode.RedGreen => PresentationColorblindMode.RedGreen,
                ColorblindMode.BlueYellow => PresentationColorblindMode.BlueYellow,
                ColorblindMode.Achromat => PresentationColorblindMode.Achromat,
                _ => GameSettings.ColorblindSafeIconsEnabled
                    ? PresentationColorblindMode.RedGreen
                    : PresentationColorblindMode.Off,
            };
            PresentationAccess.Apply(
                GameSettings.FlashReductionEnabled,
                GameSettings.ScreenShakeEnabled,
                GameSettings.ReactionSlowMotionEnabled,
                GameSettings.ReactionCameraNudgeEnabled,
                mode);
        }

        public static void ResetCache()
        {
            _lastSettingsRevision = -1;
        }
    }
}
