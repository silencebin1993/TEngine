// PL-INF-08 / PL-AUD-01 → production/design/presentation-track/handoff/PL-INF-08.md
using System;
using System.IO;
using System.Linq;
using BinGames.Presentation;
using GameLogic.Campaign.Feedback;
using GameLogic.Settings;
using GameLogic.View.Presentation;
using GameLogic.View.Presentation.Audio;
using UnityEngine;
using AudioType = TEngine.AudioType;

namespace GameLogic.EditorTools
{
    /// <summary>子组 1A（PL-INF-08 可访问性订阅服务 + PL-AUD-01 音频框架）自检段。</summary>
    public static class Group1AValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void AccessFollow()
        {
            bool prevFlash = GameSettings.FlashReductionEnabled;
            bool prevShake = GameSettings.ScreenShakeEnabled;
            bool prevSlow = GameSettings.ReactionSlowMotionEnabled;
            bool prevNudge = GameSettings.ReactionCameraNudgeEnabled;
            ColorblindMode prevCb = GameSettings.ColorblindMode;
            int events = 0;
            Action handler = () => events++;
            PresentationAccess.Changed += handler;
            try
            {
                PresentationAccessBridge.ResetCache();
                PresentationAccessBridge.ForceSync();
                events = 0;

                GameSettings.SetFlashReductionEnabled(!prevFlash);
                PresentationAccessBridge.Sync();
                Expect(PresentationAccess.FlashReduction == !prevFlash && Mathf.Approximately(PresentationAccess.FlashScale, !prevFlash ? PresentationAccess.ReducedFlashScale : 1f),
                    "FlashReduction 切换 1 帧内同步 PresentationAccess.FlashScale");

                GameSettings.SetScreenShakeEnabled(!prevShake);
                PresentationAccessBridge.Sync();
                Expect(PresentationAccess.ShakeAllowed == !prevShake, "ScreenShake 切换 1 帧内同步 PresentationAccess.ShakeAllowed");

                GameSettings.SetReactionSlowMotionEnabled(!prevSlow);
                PresentationAccessBridge.Sync();
                Expect(PresentationAccess.SlowMotionAllowed == !prevSlow, "ReactionSlowMotion 切换 1 帧内同步 PresentationAccess.SlowMotionAllowed");

                GameSettings.SetReactionCameraNudgeEnabled(!prevNudge);
                PresentationAccessBridge.Sync();
                Expect(PresentationAccess.NudgeAllowed == !prevNudge, "ReactionCameraNudge 切换 1 帧内同步 PresentationAccess.NudgeAllowed");

                ColorblindMode nextCb = prevCb == ColorblindMode.BlueYellow ? ColorblindMode.Off : ColorblindMode.BlueYellow;
                GameSettings.SetColorblindMode(nextCb);
                PresentationAccessBridge.Sync();
                Expect((int)PresentationAccess.ColorblindMode == (int)nextCb, "ColorblindMode 切换 1 帧内同步 PresentationAccess.ColorblindMode");
                Expect(events == 5, $"5 项可访问性切换各触发 1 次 Changed（实测 {events}）");

                bool zero = PresentationValidate.MeasureZeroAlloc(() =>
                {
                    for (int i = 0; i < 300; i++)
                    {
                        PresentationAccessBridge.Sync();
                    }
                }, out string detail);
                Expect(zero, $"PresentationAccessBridge.Sync 稳态 300 帧 0 GC：{detail}");
            }
            finally
            {
                PresentationAccess.Changed -= handler;
                GameSettings.SetFlashReductionEnabled(prevFlash);
                GameSettings.SetScreenShakeEnabled(prevShake);
                GameSettings.SetReactionSlowMotionEnabled(prevSlow);
                GameSettings.SetReactionCameraNudgeEnabled(prevNudge);
                GameSettings.SetColorblindMode(prevCb);
                PresentationAccessBridge.ForceSync();
            }
        }

        public static void AccessCoverage()
        {
            string[] dirs = PresentationValidate.PlSourceDirs.Where(Directory.Exists).ToArray();
            string[] files = dirs.SelectMany(d => Directory.GetFiles(d, "*.cs", SearchOption.AllDirectories)).ToArray();
            string[] keys =
            {
                "GameSettings.FlashReductionEnabled",
                "GameSettings.ScreenShakeEnabled",
                "GameSettings.ReactionSlowMotionEnabled",
                "GameSettings.ReactionCameraNudgeEnabled",
                "GameSettings.ColorblindSafeIconsEnabled",
            };
            var offenders = files
                .Where(f => Path.GetFileName(f) != "PresentationAccessBridge.cs")
                .Where(f =>
                {
                    string t = File.ReadAllText(f);
                    return keys.Any(t.Contains);
                })
                .Select(Path.GetFileName)
                .ToArray();
            Expect(offenders.Length == 0,
                $"PL 源码仅允许 PresentationAccessBridge 读取 5 项 GameSettings 可访问性开关（违规 {offenders.Length}：{string.Join(", ", offenders)}）");

            int declared = PresentationFeatureRegistry.Features.Count(f => f.AccessUse != PresentationAccessUse.None);
            Expect(declared >= 4, $"Registry 已声明可访问性用途的功能数 = {declared}（≥4）");
        }

        public static void Audio()
        {
            bool prevHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool prevAudio = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.AudioId);
            try
            {
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.AudioId, false);
                PresentationAudio.Install();
                PresentationAudio.SyncHook();
                int req0 = FeedbackCues.SfxRequestCount;
                FeedbackCues.Raise(FeedbackCueId.BossLockoutWarning);
                Expect(!PresentationAudio.IsHookAttached && FeedbackCues.SfxRequestCount >= req0,
                    "PL-AUD-01 开关关时钩子为空且不影响原 FeedbackCues 路径");

                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.AudioId, true);
                PresentationAudio.ResetAll();
                PresentationAudio.SyncHook();
                PresentationAudio.SetTestVolumes(0.8f, 1.0f);

                for (int i = 0; i < 50; i++)
                {
                    PresentationAudio.TryPlay("sfx_test_cap", AudioType.Sound, 1f, null, PresentationAudioPriority.Combat, 1.0f, 0f);
                }
                Expect(PresentationAudio.GetActiveCountForSfx("sfx_test_cap") <= PresentationAudio.DefaultPerSfxCap,
                    $"同一 sfx 触发 50 次同时占用 ≤ {PresentationAudio.DefaultPerSfxCap}（实测 {PresentationAudio.GetActiveCountForSfx("sfx_test_cap")}）");
                Expect(PresentationAudio.GetActiveVoiceCount(false) <= PresentationAudio.CombatPoolSize,
                    $"战斗声部池不超过上限 {PresentationAudio.CombatPoolSize}");

                PresentationAudio.ResetAll();
                for (int i = 0; i < PresentationAudio.CombatPoolSize; i++)
                {
                    PresentationAudio.TryPlay($"sfx_fill_{i}", AudioType.Sound, 1f, null, PresentationAudioPriority.Combat, 2.0f, 0f);
                }
                bool stoleOk = PresentationAudio.TryPlay("sfx_warning_alert", AudioType.Sound, 1f, null, PresentationAudioPriority.AlertBoss, 1.0f, 0f);
                Expect(stoleOk && PresentationAudio.StolenCount >= 1 && PresentationAudio.GetActiveCountForSfx("sfx_warning_alert") == 1,
                    $"池满触发警报必得声部并抢占最低优先级最老槽（stolen={PresentationAudio.StolenCount}）");

                float panL = PresentationAudio.ComputePanFromViewportX(0.1f);
                float panC = PresentationAudio.ComputePanFromViewportX(0.5f);
                float panR = PresentationAudio.ComputePanFromViewportX(0.9f);
                Expect(panL <= -0.6f && Mathf.Abs(panC) <= 0.05f && panR >= 0.6f,
                    $"声像计算：左={panL:F2}（≤-0.6）中={panC:F2}（|x|≤0.05）右={panR:F2}（≥0.6）");

                PresentationAudio.SetTestVolumes(0.8f, 1.0f);
                PresentationAudio.TryPlay("sfx_boss_phase", AudioType.Sound, 1f, null, PresentationAudioPriority.AlertBoss, 0.5f, 0f);
                float duckStart = PresentationAudio.CurrentDuckFactor;
                for (int i = 0; i < 6; i++) PresentationAudio.Tick(0.25f);
                float duckEnd = PresentationAudio.CurrentDuckFactor;
                Expect(duckStart <= 0.55f && duckEnd >= 0.95f && Mathf.Approximately(PresentationAudio.EffectiveMusicVolume, GameSettings.MusicVolume * duckEnd),
                    $"闪避曲线压低到 {duckStart:F2}（≤0.55）并于 1.5s 恢复至 {duckEnd:F2}（≥0.95），叠乘设置音量");

                PresentationAudio.StartLoop("l1", "sfx_hum", Vector3.zero, 1f);
                PresentationAudio.StartLoop("l2", "sfx_wind", Vector3.one, 1f);
                PresentationAudio.StopLoop("l1");
                int midLoops = PresentationAudio.ActiveLoopCount;
                PresentationAudio.OnLeaveSiteOrReload();
                Expect(midLoops == 1 && PresentationAudio.ActiveLoopCount == 0,
                    $"循环音 Start/Stop 成对且切区全停（mid={midLoops}, after={PresentationAudio.ActiveLoopCount}）");

                PresentationAudio.ResetAll();
                PresentationAudio.Tick(0.016f);
                bool zero = PresentationValidate.MeasureZeroAlloc(() =>
                {
                    for (int i = 0; i < 120; i++)
                    {
                        PresentationAudio.Tick(0.016f);
                    }
                }, out string allocDetail);
                Expect(zero, $"PresentationAudio.Tick 稳态 120 帧 0 GC：{allocDetail}");
            }
            finally
            {
                PresentationAudio.ResetAll();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, prevHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.AudioId, prevAudio);
                PresentationAudio.SyncHook();
            }
        }
    }
}
