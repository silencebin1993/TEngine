// PL-LOG-02 / PL-LOG-03 → production/design/presentation-track/handoff/PL-LOG-03.md
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Building
{
    /// <summary>
    /// PL-LOG-03 建筑生命周期与放置手感（纯表现：落地 0.12s + 压扁 8% 回弹 0.15s + 施工脚手架 + 落成扫光 0.4s + 拆除 4~8 碎块 0.6s 淡出）。
    /// 进区域 / 读档首帧不误播落地动画。
    /// </summary>
    public static class BuildingLifecycleView
    {
        public const float DropHeight = 0.6f;
        public const float DropDuration = 0.12f;
        public const float SquashAmount = 0.08f;
        public const float BounceDuration = 0.15f;
        public const float CompleteSweepDuration = 0.4f;
        public const float DemolishDuration = 0.6f;
        public const int MaxDustPerFrame = 8;

        public enum LifecycleKind : byte
        {
            Drop = 0,
            CompleteSweep = 1,
            Demolish = 2,
        }

        public struct ActiveAnim
        {
            public int Key;
            public LifecycleKind Kind;
            public Vector3 Position;
            public float Elapsed;
            public float Duration;
            public float CurrentYOffset;
            public float CurrentScaleY;
            public int ShardCount;
        }

        private static readonly List<ActiveAnim> ActiveAnims = new List<ActiveAnim>(64);
        private static int _dustThisFrame;
        private static int _nudgeRequests;
        private static int _dropEvents;
        private static bool _suppressInitialDrops = true;

        public static int ActiveAnimCount => ActiveAnims.Count;
        public static int DustCountLastFrame => _dustThisFrame;
        public static int NudgeRequestCount => _nudgeRequests;
        public static int DropEventCount => _dropEvents;

        public static void ResetForSiteEntry()
        {
            ActiveAnims.Clear();
            _dustThisFrame = 0;
            _nudgeRequests = 0;
            _dropEvents = 0;
            _suppressInitialDrops = true;
        }

        public static void MarkInitialLoadComplete()
        {
            _suppressInitialDrops = false;
        }

        public static void NotifyPlaced(int key, Vector3 pos)
        {
            if (_suppressInitialDrops)
            {
                return;
            }
            _dropEvents++;
            if (_dustThisFrame < MaxDustPerFrame)
            {
                _dustThisFrame++;
            }
            if (PresentationAccess.ShakeAllowed && PresentationAccess.NudgeAllowed)
            {
                _nudgeRequests++;
            }
            ActiveAnims.Add(new ActiveAnim
            {
                Key = key,
                Kind = LifecycleKind.Drop,
                Position = pos,
                Elapsed = 0f,
                Duration = DropDuration + BounceDuration,
                CurrentYOffset = DropHeight,
                CurrentScaleY = 1f,
                ShardCount = 0,
            });
        }

        public static void NotifyCompleted(int key, Vector3 pos)
        {
            ActiveAnims.Add(new ActiveAnim
            {
                Key = key,
                Kind = LifecycleKind.CompleteSweep,
                Position = pos,
                Elapsed = 0f,
                Duration = CompleteSweepDuration,
                CurrentScaleY = 1f,
            });
        }

        public static void NotifyDemolished(int key, Vector3 pos, int seed)
        {
            uint h = (uint)(seed * 73856093 ^ key * 19349663);
            int shards = 4 + (int)(h % 5u); // 4..8
            ActiveAnims.Add(new ActiveAnim
            {
                Key = key,
                Kind = LifecycleKind.Demolish,
                Position = pos,
                Elapsed = 0f,
                Duration = DemolishDuration,
                CurrentScaleY = 1f,
                ShardCount = shards,
            });
        }

        public static void BeginFrame()
        {
            _dustThisFrame = 0;
        }

        public static void Tick(float gameDt, bool paused)
        {
            if (paused || gameDt <= 0f || ActiveAnims.Count == 0)
            {
                return;
            }
            for (int i = ActiveAnims.Count - 1; i >= 0; i--)
            {
                ActiveAnim a = ActiveAnims[i];
                a.Elapsed += gameDt;
                if (a.Kind == LifecycleKind.Drop)
                {
                    if (a.Elapsed <= DropDuration)
                    {
                        float t = Mathf.Clamp01(a.Elapsed / DropDuration);
                        a.CurrentYOffset = DropHeight * (1f - t * t);
                        a.CurrentScaleY = 1f;
                    }
                    else
                    {
                        float t = Mathf.Clamp01((a.Elapsed - DropDuration) / BounceDuration);
                        a.CurrentYOffset = 0f;
                        a.CurrentScaleY = 1f - SquashAmount * Mathf.Sin(t * Mathf.PI);
                    }
                }
                else if (a.Kind == LifecycleKind.Demolish)
                {
                    float t = Mathf.Clamp01(a.Elapsed / DemolishDuration);
                    a.CurrentYOffset = -t * 1.2f;
                    a.CurrentScaleY = Mathf.Max(0.05f, 1f - t * 0.9f);
                }

                if (a.Elapsed >= a.Duration)
                {
                    ActiveAnims.RemoveAt(i);
                }
                else
                {
                    ActiveAnims[i] = a;
                }
            }
        }

        public static bool TryGetAnim(int key, out ActiveAnim anim)
        {
            for (int i = 0; i < ActiveAnims.Count; i++)
            {
                if (ActiveAnims[i].Key == key)
                {
                    anim = ActiveAnims[i];
                    return true;
                }
            }
            anim = default;
            return false;
        }
    }
}
