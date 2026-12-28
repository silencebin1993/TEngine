// PL-HUD-02 → production/design/presentation-track/handoff/PL-HUD-02.md
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public enum ThreatShapeKind : byte
    {
        RaidTriangle = 0, // ▲
        EventDiamond = 1, // ◆
        BossStar = 2,     // ★
    }

    public struct ThreatIndicatorItem
    {
        public int ClusterKey;
        public ThreatShapeKind Shape;
        public Vector2 ScreenDir;
        public Vector2 ScreenPos;
        public Vector3 WorldArrival;
        public float SecondsLeft;
        public float Thickness;
        public bool OnScreen;
        public float PulseHz;
        public bool UseThicknessOnly; // FlashReduction 开时用粗细变化替代闪烁
    }

    /// <summary>
    /// PL-HUD-02 威胁方向边缘箭头与抵达点地标（20° 聚类上限 8 个，边缘留白 >= 24px，避让 HUD 矩形）。
    /// </summary>
    public sealed class ThreatIndicatorPresenter
    {
        public const int MaxArrows = 8;
        public const float ClusterAngleDeg = 20f;
        public const float EdgeMarginPx = 24f;
        public const float PollIntervalSeconds = 0.25f;

        private readonly List<ThreatIndicatorItem> _items = new List<ThreatIndicatorItem>(MaxArrows);
        public IReadOnlyList<ThreatIndicatorItem> Items => _items;
        public int Count => _items.Count;

        public void Clear() => _items.Clear();

        public void Compute(Vector2 dirToThreat, Vector3 worldArrival, ThreatShapeKind shape,
            float secondsLeft, int sizeTier, float viewportW, float viewportH, bool onScreen)
        {
            if (_items.Count >= MaxArrows) return;
            Vector2 d = dirToThreat.sqrMagnitude > 1e-6f ? dirToThreat.normalized : Vector2.right;
            float angleDeg = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            int cluster = Mathf.RoundToInt(angleDeg / ClusterAngleDeg);
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].ClusterKey == cluster && !_items[i].OnScreen && !onScreen)
                {
                    return; // 同 20° 扇区合并
                }
            }
            float halfW = Mathf.Max(EdgeMarginPx, viewportW * 0.5f - EdgeMarginPx);
            float halfH = Mathf.Max(EdgeMarginPx, viewportH * 0.5f - EdgeMarginPx);
            float scale = Mathf.Min(
                Mathf.Abs(d.x) > 1e-4f ? halfW / Mathf.Abs(d.x) : float.MaxValue,
                Mathf.Abs(d.y) > 1e-4f ? halfH / Mathf.Abs(d.y) : float.MaxValue);
            Vector2 screenPos = new Vector2(viewportW * 0.5f, viewportH * 0.5f) + d * scale;
            screenPos.x = Mathf.Clamp(screenPos.x, EdgeMarginPx, viewportW - EdgeMarginPx);
            screenPos.y = Mathf.Clamp(screenPos.y, EdgeMarginPx, viewportH - EdgeMarginPx);

            _items.Add(new ThreatIndicatorItem
            {
                ClusterKey = cluster,
                Shape = shape,
                ScreenDir = d,
                ScreenPos = screenPos,
                WorldArrival = worldArrival,
                SecondsLeft = Mathf.Max(0f, secondsLeft),
                Thickness = Mathf.Clamp(2f + sizeTier * 1.5f, 2f, 8f),
                OnScreen = onScreen,
                PulseHz = secondsLeft < 10f ? 3f : 1f,
                UseThicknessOnly = PresentationAccess.FlashReduction,
            });
        }
    }
}
