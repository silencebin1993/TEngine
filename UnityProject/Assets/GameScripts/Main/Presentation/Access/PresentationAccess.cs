// PL-INF-08 → production/design/presentation-track/handoff/PL-INF-08.md
using System;

namespace BinGames.Presentation
{
    /// <summary>PL-INF-08 功能声明其依赖的可访问性通道。</summary>
    [Flags]
    public enum PresentationAccessUse
    {
        None = 0,
        Flash = 1 << 0,
        Shake = 1 << 1,
        SlowMotion = 1 << 2,
        Nudge = 1 << 3,
        Colorblind = 1 << 4,
    }

    /// <summary>PL-INF-08 色盲档位（预留 3 档与 GameSettings.ColorblindMode 对齐）。</summary>
    public enum PresentationColorblindMode
    {
        Off = 0,
        RedGreen = 1,
        BlueYellow = 2,
        Achromat = 3,
    }

    /// <summary>
    /// PL-INF-08 可访问性订阅服务（AOT、每帧 O(1)、零 GC）。
    /// 所有 PL 表现模块统一从这里取闪光 / 震屏 / 慢放 / 镜头推动 / 色盲系数，不直接读 GameSettings。
    /// </summary>
    public static class PresentationAccess
    {
        public const float ReducedFlashScale = 0.3f;

        private static bool _flashReduction;
        private static bool _shakeAllowed = true;
        private static bool _slowMotionAllowed = true;
        private static bool _nudgeAllowed = true;
        private static PresentationColorblindMode _colorblindMode = PresentationColorblindMode.Off;

        public static bool FlashReduction => _flashReduction;
        public static float FlashScale => _flashReduction ? ReducedFlashScale : 1f;
        public static bool ShakeAllowed => _shakeAllowed;
        public static bool SlowMotionAllowed => _slowMotionAllowed;
        public static bool NudgeAllowed => _nudgeAllowed;
        public static PresentationColorblindMode ColorblindMode => _colorblindMode;
        public static bool ColorblindSafeIcons => _colorblindMode != PresentationColorblindMode.Off;
        public static bool MotionReduced => !_shakeAllowed || !_slowMotionAllowed || !_nudgeAllowed;
        public static int Revision { get; private set; }

        public static event Action Changed;

        public static void Apply(
            bool flashReduction,
            bool shakeAllowed,
            bool slowMotionAllowed,
            bool nudgeAllowed,
            PresentationColorblindMode colorblindMode)
        {
            if (_flashReduction == flashReduction
                && _shakeAllowed == shakeAllowed
                && _slowMotionAllowed == slowMotionAllowed
                && _nudgeAllowed == nudgeAllowed
                && _colorblindMode == colorblindMode)
            {
                return;
            }

            _flashReduction = flashReduction;
            _shakeAllowed = shakeAllowed;
            _slowMotionAllowed = slowMotionAllowed;
            _nudgeAllowed = nudgeAllowed;
            _colorblindMode = colorblindMode;
            Revision++;
            Changed?.Invoke();
        }

        public static void ResetToDefaults()
        {
            Apply(false, true, true, true, PresentationColorblindMode.Off);
        }
    }
}
