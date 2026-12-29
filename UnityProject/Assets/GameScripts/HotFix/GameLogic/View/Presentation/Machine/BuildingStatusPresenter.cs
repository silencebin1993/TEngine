// PL-LOG-02 / PL-LOG-03 → production/design/presentation-track/handoff/PL-LOG-02.md
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Campaign;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Feedback;
using GameLogic.View.Presentation.Building;
using UnityEngine;

namespace GameLogic.View.Presentation.Machine
{
    /// <summary>
    /// PL-LOG-02 建筑 11 态共享只读缓存（事件驱动，静止时每帧 ≤ 4 座低频复核）。
    /// 供 PL-LOG-03 / PL-MAT-02 / PL-NIGHT-01 直接复用。
    /// </summary>
    public static class BuildingStatusPresenter
    {
        public const int MaxRevalidatePerFrame = 4;

        private static readonly Dictionary<string, int> KeyToSlot = new Dictionary<string, int>(256, StringComparer.Ordinal);
        private static readonly Dictionary<string, BuildingStatusKind> CachedStatus = new Dictionary<string, BuildingStatusKind>(256, StringComparer.Ordinal);
        private static readonly Dictionary<string, BuildingRecord> KnownRecords = new Dictionary<string, BuildingRecord>(256, StringComparer.Ordinal);
        private static readonly List<string> RoundRobinKeys = new List<string>(256);

        private static MachineStatusAnimator _animator;
        private static int _rrCursor;
        private static int _evalCalls;
        private static bool _installed;

        public static int CachedCount => CachedStatus.Count;
        public static int EvaluateCallCount => _evalCalls;
        public static int ActiveRotorCount => _animator?.ActiveRotorCount ?? 0;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            _animator ??= new MachineStatusAnimator(1024);
            PresentationBuildingHooks.Reset += OnReset;
            PresentationBuildingHooks.Placed += OnPlaced;
            PresentationBuildingHooks.VisualChanged += OnVisualChanged;
            PresentationBuildingHooks.Removed += OnRemoved;
        }

        public static void Uninstall()
        {
            if (!_installed) return;
            _installed = false;
            PresentationBuildingHooks.Reset -= OnReset;
            PresentationBuildingHooks.Placed -= OnPlaced;
            PresentationBuildingHooks.VisualChanged -= OnVisualChanged;
            PresentationBuildingHooks.Removed -= OnRemoved;
            Clear();
            if (_animator != null)
            {
                _animator.Dispose();
                _animator = null;
            }
        }

        public static void Clear()
        {
            KeyToSlot.Clear();
            CachedStatus.Clear();
            KnownRecords.Clear();
            RoundRobinKeys.Clear();
            _rrCursor = 0;
            _evalCalls = 0;
            _animator?.Clear();
            BuildingLifecycleView.ResetForSiteEntry();
        }

        public static bool TryGetStatus(string key, out BuildingStatusKind kind)
        {
            if (key != null && CachedStatus.TryGetValue(key, out kind)) return true;
            kind = BuildingStatusKind.Idle;
            return false;
        }

        public static void Tick(float gameDt, float orthoSize, bool paused)
        {
            if (_animator == null) return;
            BuildingLifecycleView.BeginFrame();
            BuildingLifecycleView.Tick(gameDt, paused);

            CampaignState st = CampaignSession.Current;
            int total = RoundRobinKeys.Count;
            if (st != null && total > 0)
            {
                int checks = Mathf.Min(MaxRevalidatePerFrame, total);
                for (int i = 0; i < checks; i++)
                {
                    if (_rrCursor >= total) _rrCursor = 0;
                    string key = RoundRobinKeys[_rrCursor++];
                    if (KnownRecords.TryGetValue(key, out BuildingRecord rec))
                    {
                        EvaluateAndCache(st, key, rec);
                    }
                }
            }
            _animator.Tick(gameDt, orthoSize, paused);
        }

        public static void EvaluateAndCache(CampaignState state, string key, BuildingRecord rec)
        {
            if (state == null || string.IsNullOrEmpty(key) || rec == null) return;
            BuildingStatus res = BuildingStatusService.Evaluate(state, rec);
            _evalCalls++;
            CachedStatus[key] = res.Kind;
            KnownRecords[key] = rec;
            if (_animator != null)
            {
                int existing = KeyToSlot.TryGetValue(key, out int s) ? s : -1;
                int slot = _animator.AddOrSet(existing, (int)res.Kind);
                if (slot >= 0 && existing < 0)
                {
                    KeyToSlot[key] = slot;
                    RoundRobinKeys.Add(key);
                }
            }
        }

        private static void OnReset()
        {
            Clear();
        }

        private static void OnPlaced(BuildingRecord rec, GameObject go)
        {
            if (rec == null || go == null) return;
            string key = rec.BuildingId ?? go.name;
            EvaluateAndCache(CampaignSession.Current, key, rec);
            BuildingLifecycleView.NotifyPlaced(key.GetHashCode(), go.transform.position);
            if (PresentationAccess.NudgeAllowed && PresentationAccess.ShakeAllowed)
            {
                CameraNudge.Begin(go.transform.position, 0.12f, 0.015f);
            }
            VfxPool.Spawn(65, VfxPriority.P3_Ambient, go.transform.position, 0.65f, 0.25f, PresentationAccess.FlashReduction);
        }

        private static void OnVisualChanged(BuildingRecord rec, GameObject go)
        {
            if (rec == null || go == null) return;
            string key = rec.BuildingId ?? go.name;
            BuildingStatusKind prev = CachedStatus.TryGetValue(key, out BuildingStatusKind p) ? p : BuildingStatusKind.Building;
            EvaluateAndCache(CampaignSession.Current, key, rec);
            if (prev == BuildingStatusKind.Building && CachedStatus.TryGetValue(key, out BuildingStatusKind cur) && cur == BuildingStatusKind.Working)
            {
                BuildingLifecycleView.NotifyCompleted(key.GetHashCode(), go.transform.position);
            }
        }

        private static void OnRemoved(string key, Vector3 pos)
        {
            if (string.IsNullOrEmpty(key)) return;
            BuildingLifecycleView.NotifyDemolished(key.GetHashCode(), pos, 9201);
            CachedStatus.Remove(key);
            KnownRecords.Remove(key);
            KeyToSlot.Remove(key);
            int idx = RoundRobinKeys.IndexOf(key);
            if (idx >= 0)
            {
                int last = RoundRobinKeys.Count - 1;
                if (idx != last)
                {
                    RoundRobinKeys[idx] = RoundRobinKeys[last];
                }
                RoundRobinKeys.RemoveAt(last);
                if (_rrCursor > idx && _rrCursor > 0)
                {
                    _rrCursor--;
                }
            }
        }
    }
}
