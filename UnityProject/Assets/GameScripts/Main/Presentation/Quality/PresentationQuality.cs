// PL-INF-06 → production/design/presentation-track/handoff/PL-INF-06.md
using System;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public enum QualityTier : byte
    {
        Low = 0,
        Medium = 1,
        High = 2,
    }

    public interface IPresentationQualitySource
    {
        QualityTier GetPreferredTier();
    }

    /// <summary>
    /// PL-INF-06 画质注册表与默认关闭的自动降级滞回控制器（0 GC）。
    /// 超预算持续 3s 降一档；低于预算 80% 持续 10s 升一档；两次切换间隔 >= 3s 防振荡。
    /// </summary>
    public static class PresentationQuality
    {
        public const float DowngradeHoldSeconds = 3.0f;
        public const float UpgradeHoldSeconds = 10.0f;
        public const float SwitchCooldownSeconds = 3.0f;
        public const float TargetFrameMs = 8.33f;

        private static QualityTier _tier = QualityTier.High;
        private static bool _autoDowngradeEnabled;
        private static float _overTimer;
        private static float _underTimer;
        private static float _cooldownTimer;
        private static int _switchCount;

        public static QualityTier CurrentTier => _tier;
        public static bool AutoDowngradeEnabled { get => _autoDowngradeEnabled; set => _autoDowngradeEnabled = value; }
        public static int SwitchCount => _switchCount;
        public static float TierMultiplier => _tier == QualityTier.High ? 1.0f : (_tier == QualityTier.Medium ? 0.75f : 0.5f);

        public static void SetTier(QualityTier tier)
        {
            if (_tier == tier) return;
            _tier = tier;
            _switchCount++;
        }

        public static void ResetForTests(QualityTier initial = QualityTier.High)
        {
            _tier = initial;
            _autoDowngradeEnabled = false;
            _overTimer = 0f;
            _underTimer = 0f;
            _cooldownTimer = 0f;
            _switchCount = 0;
        }

        public static void FeedFrameTime(float frameMs, float dtSeconds)
        {
            if (!_autoDowngradeEnabled || dtSeconds <= 0f) return;
            if (_cooldownTimer > 0f)
            {
                _cooldownTimer = math.max(0f, _cooldownTimer - dtSeconds);
                return;
            }
            if (frameMs > TargetFrameMs)
            {
                _overTimer += dtSeconds;
                _underTimer = 0f;
                if (_overTimer >= DowngradeHoldSeconds && _tier > QualityTier.Low)
                {
                    SetTier(_tier - 1);
                    _overTimer = 0f;
                    _cooldownTimer = SwitchCooldownSeconds;
                }
            }
            else if (frameMs < TargetFrameMs * 0.8f)
            {
                _underTimer += dtSeconds;
                _overTimer = 0f;
                if (_underTimer >= UpgradeHoldSeconds && _tier < QualityTier.High)
                {
                    SetTier(_tier + 1);
                    _underTimer = 0f;
                    _cooldownTimer = SwitchCooldownSeconds;
                }
            }
            else
            {
                _overTimer = 0f;
                _underTimer = 0f;
            }
        }
    }
}
