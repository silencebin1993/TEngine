// PL-CAM-03 → production/design/presentation-track/handoff/PL-CAM-03.md
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Narrative;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-CAM-03 镜头序列库（扩展 CutsceneCamera）：pl_boss_intro / pl_reveal / pl_ending。
    /// Esc/任意键瞬间还原，同首领每局仅播一次，ReducedMotion 开启时零位移直达终态。
    /// </summary>
    public static class CutsceneShots
    {
        public const string BossIntro = "pl_boss_intro";
        public const string Reveal = "pl_reveal";
        public const string Ending = "pl_ending";

        private static readonly HashSet<string> PlayedBosses = new HashSet<string>();
        private static string _activeShot;
        private static float _elapsed;
        private static float _duration;

        public static bool IsPlaying => !string.IsNullOrEmpty(_activeShot);
        public static string ActiveShot => _activeShot;
        public static float Elapsed => _elapsed;

        public static void Install() => CutsceneCamera.PlShotHook = TryBeginShot;
        public static void Uninstall() { CutsceneCamera.PlShotHook = null; Skip(); PlayedBosses.Clear(); }

        public static bool TryBeginShot(string shotName)
        {
            if (string.IsNullOrEmpty(shotName)) return false;
            if (shotName != BossIntro && shotName != Reveal && shotName != Ending) return false;
            if (PresentationAccess.MotionReduced)
            {
                _activeShot = null;
                return true; // 减少动态：零位移直接吞下
            }
            _activeShot = shotName;
            _elapsed = 0f;
            _duration = shotName == BossIntro ? 2.1f : 1.0f;
            return true;
        }

        public static bool TryBeginBossOnce(string bossId)
        {
            if (string.IsNullOrEmpty(bossId) || !PlayedBosses.Add(bossId)) return false;
            return TryBeginShot(BossIntro);
        }

        public static void Advance(float realDt)
        {
            if (!IsPlaying || realDt <= 0f) return;
            _elapsed += realDt;
            if (_elapsed >= _duration) Skip();
        }

        public static void Skip()
        {
            _activeShot = null;
            _elapsed = 0f;
            _duration = 0f;
        }

        public static void ResetSession()
        {
            Skip();
            PlayedBosses.Clear();
        }
    }
}
