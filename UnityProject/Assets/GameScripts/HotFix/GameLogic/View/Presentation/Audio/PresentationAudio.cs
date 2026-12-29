// PL-AUD-01 → production/design/presentation-track/handoff/PL-AUD-01.md
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Campaign.Feedback;
using GameLogic.Settings;
using UnityEngine;
using AudioType = TEngine.AudioType;

namespace GameLogic.View.Presentation.Audio
{
    public enum PresentationAudioPriority
    {
        Ambient = 0,
        Combat = 1,
        Interact = 2,
        AlertBoss = 3,
    }

    /// <summary>
    /// PL-AUD-01 音频框架（只管声部池、屏幕横坐标左右声像、并发上限、优先级抢占、循环与闪避；不新增音频资产，遵守 D29）。
    /// 逻辑状态表独立于真实 AudioSource.isPlaying，保证无音频设备的 batchmode 也能精确验证。
    /// </summary>
    public static class PresentationAudio
    {
        public const int CombatPoolSize = 16;
        public const int UiPoolSize = 6;
        public const int DefaultPerSfxCap = 3;
        public const float DuckMinFactor = 0.45f;
        public const float DuckRecoverSeconds = 1.2f;

        public struct VoiceSlot
        {
            public bool Active;
            public bool IsUi;
            public string SfxId;
            public PresentationAudioPriority Priority;
            public float Volume;
            public float PanStereo;
            public double StartedAt;
            public double ExpiresAt;
            public long Serial;
            public AudioSource Source;
        }

        private struct LoopEntry
        {
            public string SfxId;
            public Vector3 WorldPos;
            public float Pitch;
            public AudioSource Source;
        }

        private static readonly VoiceSlot[] CombatVoices = new VoiceSlot[CombatPoolSize];
        private static readonly VoiceSlot[] UiVoices = new VoiceSlot[UiPoolSize];
        private static readonly Dictionary<string, LoopEntry> Loops = new Dictionary<string, LoopEntry>(16, StringComparer.Ordinal);
        private static readonly Dictionary<string, int> PerSfxActiveCount = new Dictionary<string, int>(32, StringComparer.Ordinal);
        private static readonly HashSet<string> DuckTriggers = new HashSet<string>(StringComparer.Ordinal)
        {
            "sfx_boss_phase",
            "sfx_boss_destroyed",
            "sfx_raid_arrive",
            "sfx_core_hit",
            "sfx_warning_alert",
        };

        private static bool _installed;
        private static double _clockSeconds;
        private static long _nextSerial = 1;
        private static float _duckFactor = 1f;
        private static float _duckTimer;
        private static int _lastSettingsRev = -1;
        private static float _userMusicVolume = 1f;
        private static float _userSfxVolume = 1f;
        private static Transform _root;
        private static Camera _cachedCamera;

        public static int DroppedCount { get; private set; }
        public static int StolenCount { get; private set; }
        public static float CurrentDuckFactor => _duckFactor;
        public static float EffectiveMusicVolume => _userMusicVolume * _duckFactor;
        public static float EffectiveBackgroundSfxVolume => _userSfxVolume * _duckFactor;
        public static int ActiveLoopCount => Loops.Count;
        public static float LastPanStereo { get; private set; }

        public static bool IsEnabled =>
            PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId)
            && PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.AudioId);

        public static void Install()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            SyncHook();
        }

        public static bool IsHookAttached => FeedbackCues.PresentationAudioHook != null;

        public static void SyncHook()
        {
            if (IsEnabled)
            {
                _cachedHook ??= TryPlayHook;
                FeedbackCues.PresentationAudioHook = _cachedHook;
            }
            else
            {
                FeedbackCues.PresentationAudioHook = null;
            }
        }

        private static Func<string, AudioType, float, Vector3?, bool> _cachedHook;

        public static void ResetAll()
        {
            ClearPool(CombatVoices);
            ClearPool(UiVoices);
            StopAllLoops();
            PerSfxActiveCount.Clear();
            DroppedCount = 0;
            StolenCount = 0;
            _duckFactor = 1f;
            _duckTimer = 0f;
            _clockSeconds = 0;
            LastPanStereo = 0f;
        }

        public static void Tick(float dt)
        {
            SyncHook();
            if (!IsEnabled)
            {
                return;
            }

            if (_lastSettingsRev != GameSettings.Revision)
            {
                _lastSettingsRev = GameSettings.Revision;
                _userMusicVolume = Mathf.Clamp01(GameSettings.MusicVolume);
                _userSfxVolume = Mathf.Clamp01(GameSettings.SfxVolume);
            }

            float step = Mathf.Max(0f, dt);
            _clockSeconds += step;

            ExpireVoices(CombatVoices);
            ExpireVoices(UiVoices);

            if (_duckTimer > 0f)
            {
                _duckTimer = Mathf.Max(0f, _duckTimer - step);
                float t = 1f - (_duckTimer / DuckRecoverSeconds);
                _duckFactor = Mathf.Lerp(DuckMinFactor, 1f, Mathf.Clamp01(t));
            }
            else
            {
                _duckFactor = 1f;
            }
        }

        public static void OnLeaveSiteOrReload()
        {
            StopAllLoops();
            ClearPool(CombatVoices);
            PerSfxActiveCount.Clear();
        }

        public static float ComputePanFromViewportX(float viewportX)
        {
            float centered = (Mathf.Clamp01(viewportX) - 0.5f) * 2f;
            return Mathf.Clamp(centered, -1f, 1f);
        }

        internal static void SetCamera(Camera cam)
        {
            if (cam != null)
            {
                _cachedCamera = cam;
            }
        }

        public static float ComputePanForWorld(Vector3? worldPos)
        {
            if (!worldPos.HasValue)
            {
                return 0f;
            }
            Camera cam = _cachedCamera;
            if (cam == null)
            {
                cam = Camera.main;
                _cachedCamera = cam;
            }
            if (cam == null)
            {
                return 0f;
            }
            Vector3 vp = cam.WorldToViewportPoint(worldPos.Value);
            return ComputePanFromViewportX(vp.x);
        }

        public static bool TryPlay(
            string sfxId,
            AudioType channel,
            float volume,
            Vector3? worldPos,
            PresentationAudioPriority priority,
            float durationSeconds = 0.6f,
            float? panOverride = null)
        {
            if (!IsEnabled || string.IsNullOrEmpty(sfxId))
            {
                return false;
            }

            float pan = panOverride.HasValue ? Mathf.Clamp(panOverride.Value, -1f, 1f) : ComputePanForWorld(worldPos);
            LastPanStereo = pan;

            bool isUi = channel == AudioType.UISound;
            VoiceSlot[] pool = isUi ? UiVoices : CombatVoices;

            if (IsDuckTrigger(sfxId, priority))
            {
                _duckTimer = DuckRecoverSeconds;
                _duckFactor = DuckMinFactor;
            }

            int activeForId = PerSfxActiveCount.TryGetValue(sfxId, out int c) ? c : 0;
            if (activeForId >= DefaultPerSfxCap)
            {
                DroppedCount++;
                return true;
            }

            int slotIdx = FindFreeSlot(pool);
            if (slotIdx < 0)
            {
                slotIdx = FindStealCandidate(pool, priority);
                if (slotIdx < 0)
                {
                    DroppedCount++;
                    return true;
                }
                ReleaseSlot(pool, slotIdx);
                StolenCount++;
            }

            float volScale = (priority < PresentationAudioPriority.Interact) ? _duckFactor : 1f;
            float clampedVol = Mathf.Clamp01(volume * volScale);
            ref VoiceSlot slot = ref pool[slotIdx];
            slot.Active = true;
            slot.IsUi = isUi;
            slot.SfxId = sfxId;
            slot.Priority = priority;
            slot.Volume = clampedVol;
            slot.PanStereo = pan;
            slot.StartedAt = _clockSeconds;
            slot.ExpiresAt = _clockSeconds + Math.Max(0.05f, durationSeconds);
            slot.Serial = _nextSerial++;
            PerSfxActiveCount[sfxId] = activeForId + 1;

            if (Application.isPlaying && slot.Source != null)
            {
                slot.Source.volume = clampedVol;
                slot.Source.panStereo = pan;
            }
            return true;
        }

        public static void StartLoop(string key, string sfxId, Vector3 worldPos, float pitch = 1f)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(sfxId))
            {
                return;
            }
            Loops[key] = new LoopEntry
            {
                SfxId = sfxId,
                WorldPos = worldPos,
                Pitch = Mathf.Clamp(pitch, 0.25f, 3f),
                Source = null,
            };
        }

        public static void StopLoop(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return;
            }
            if (Loops.TryGetValue(key, out LoopEntry entry))
            {
                if (entry.Source != null)
                {
                    entry.Source.Stop();
                }
                Loops.Remove(key);
            }
        }

        public static void StopAllLoops()
        {
            foreach (KeyValuePair<string, LoopEntry> kv in Loops)
            {
                if (kv.Value.Source != null)
                {
                    kv.Value.Source.Stop();
                }
            }
            Loops.Clear();
        }

        public static int GetActiveCountForSfx(string sfxId)
        {
            return sfxId != null && PerSfxActiveCount.TryGetValue(sfxId, out int c) ? c : 0;
        }

        public static int GetActiveVoiceCount(bool uiPool)
        {
            VoiceSlot[] pool = uiPool ? UiVoices : CombatVoices;
            int n = 0;
            for (int i = 0; i < pool.Length; i++)
            {
                if (pool[i].Active) n++;
            }
            return n;
        }

        public static void RegisterDuckTrigger(string sfxId)
        {
            if (!string.IsNullOrEmpty(sfxId))
            {
                DuckTriggers.Add(sfxId);
            }
        }

        public static void EnsureRoot()
        {
            if (_root != null)
            {
                return;
            }
            var host = PresentationHost.Root;
            if (host != null)
            {
                var go = new GameObject("[PresentationAudio]");
                go.transform.SetParent(host, false);
                _root = go.transform;
            }
        }

        public static void SetTestVolumes(float musicVol, float sfxVol)
        {
            _userMusicVolume = Mathf.Clamp01(musicVol);
            _userSfxVolume = Mathf.Clamp01(sfxVol);
        }

        private static bool TryPlayHook(string sfxId, AudioType channel, float volume, Vector3? pos)
        {
            PresentationAudioPriority prio = channel == AudioType.UISound
                ? PresentationAudioPriority.Interact
                : (DuckTriggers.Contains(sfxId) ? PresentationAudioPriority.AlertBoss : PresentationAudioPriority.Combat);
            return TryPlay(sfxId, channel, volume, pos, prio);
        }

        private static bool IsDuckTrigger(string sfxId, PresentationAudioPriority priority)
        {
            return priority >= PresentationAudioPriority.AlertBoss || DuckTriggers.Contains(sfxId);
        }

        private static int FindFreeSlot(VoiceSlot[] pool)
        {
            for (int i = 0; i < pool.Length; i++)
            {
                if (!pool[i].Active) return i;
            }
            return -1;
        }

        private static int FindStealCandidate(VoiceSlot[] pool, PresentationAudioPriority incoming)
        {
            int best = -1;
            PresentationAudioPriority bestPrio = incoming;
            long bestSerial = long.MaxValue;
            for (int i = 0; i < pool.Length; i++)
            {
                if (!pool[i].Active) return i;
                if (pool[i].Priority > incoming) continue;
                if (best < 0 || pool[i].Priority < bestPrio || (pool[i].Priority == bestPrio && pool[i].Serial < bestSerial))
                {
                    best = i;
                    bestPrio = pool[i].Priority;
                    bestSerial = pool[i].Serial;
                }
            }
            return best;
        }

        private static void ReleaseSlot(VoiceSlot[] pool, int idx)
        {
            ref VoiceSlot s = ref pool[idx];
            if (!s.Active) return;
            if (s.SfxId != null && PerSfxActiveCount.TryGetValue(s.SfxId, out int c))
            {
                if (c <= 1) PerSfxActiveCount.Remove(s.SfxId);
                else PerSfxActiveCount[s.SfxId] = c - 1;
            }
            if (s.Source != null) s.Source.Stop();
            s.Active = false;
            s.SfxId = null;
        }

        private static void ExpireVoices(VoiceSlot[] pool)
        {
            for (int i = 0; i < pool.Length; i++)
            {
                if (pool[i].Active && _clockSeconds >= pool[i].ExpiresAt)
                {
                    ReleaseSlot(pool, i);
                }
            }
        }

        private static void ClearPool(VoiceSlot[] pool)
        {
            for (int i = 0; i < pool.Length; i++)
            {
                pool[i].Active = false;
                pool[i].SfxId = null;
            }
        }
    }

    /// <summary>PL-AUD-01 表现宿主模块。</summary>
    [PresentationTime(TimeDomain.Real)]
    public sealed class PresentationAudioModule : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.AudioId;

        public void OnEnable()
        {
            PresentationAudio.Install();
            PresentationAudio.SyncHook();
        }

        public void OnDisable()
        {
            PresentationAudio.ResetAll();
            PresentationAudio.SyncHook();
        }

        public void Tick(in PresentationFrame frame)
        {
            PresentationAudio.SetCamera(frame.Camera);
            if (frame.Paused) return;
            PresentationAudio.Tick(frame.GameDt);
        }

        public void Rebuild(RebuildReason reason)
        {
            PresentationAudio.OnLeaveSiteOrReload();
        }
    }

    /// <summary>PL-INF-08 可访问性同步宿主模块。</summary>
    [PresentationTime(TimeDomain.Real)]
    public sealed class PresentationAccessModule : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.AccessId;

        public void OnEnable() => PresentationAccessBridge.ForceSync();

        public void OnDisable() => PresentationAccess.ResetToDefaults();

        public void Tick(in PresentationFrame frame) => PresentationAccessBridge.Sync();

        public void Rebuild(RebuildReason reason) => PresentationAccessBridge.ForceSync();
    }
}
