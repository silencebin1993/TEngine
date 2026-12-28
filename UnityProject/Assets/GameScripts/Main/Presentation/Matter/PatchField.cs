// PL-LIQ-03a → production/design/presentation-track/handoff/PL-LIQ-03a.md
using System;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-LIQ-03a 斑块融合场（2 张 ARGBHalf = 8 个物质槽分通道融合，不同物质硬边不混色，
    /// 第 9 种物质起安全回退单片绘制并计数；固态保持独立块状不融合）。
    /// </summary>
    public sealed class PatchField
    {
        public const int MaxFusionSlots = 8;
        public const int MaxPatches = 1024;
        public const int GlyphCount = 17;

        public struct PatchEntry
        {
            public int MatterCode;
            public Vector2 Pos;
            public float Radius;
            public float RemainingRatio;
            public byte Solid;
            public float CrackRatio;
            public int SlotIndex; // 0..7 fusion slot, -1 fallback
        }

        private readonly int[] _slotMatter = new int[MaxFusionSlots];
        private int _usedSlots;
        private readonly PatchEntry[] _entries = new PatchEntry[MaxPatches];
        private int _count;

        public int Count => _count;
        public int UsedFusionSlots => _usedSlots;
        public int FallbackCount { get; private set; }

        public void BeginCollect()
        {
            _count = 0;
            _usedSlots = 0;
            FallbackCount = 0;
            for (int i = 0; i < MaxFusionSlots; i++) _slotMatter[i] = -1;
        }

        public int AddPatch(int matterCode, Vector2 pos, float radius, float remainingRatio, bool solid, float crackRatio = 0f)
        {
            if (_count >= MaxPatches) return -1;
            int slot = -1;
            if (!solid)
            {
                for (int i = 0; i < _usedSlots; i++)
                {
                    if (_slotMatter[i] == matterCode) { slot = i; break; }
                }
                if (slot < 0)
                {
                    if (_usedSlots < MaxFusionSlots)
                    {
                        slot = _usedSlots++;
                        _slotMatter[slot] = matterCode;
                    }
                    else
                    {
                        FallbackCount++;
                    }
                }
            }
            int idx = _count++;
            _entries[idx] = new PatchEntry
            {
                MatterCode = matterCode,
                Pos = pos,
                Radius = radius,
                RemainingRatio = Mathf.Clamp01(remainingRatio),
                Solid = solid ? (byte)1 : (byte)0,
                CrackRatio = Mathf.Clamp01(crackRatio),
                SlotIndex = slot,
            };
            return idx;
        }

        public bool TryGetPatch(int index, out PatchEntry entry)
        {
            if (index >= 0 && index < _count)
            {
                entry = _entries[index];
                return true;
            }
            entry = default;
            return false;
        }

        /// <summary>两滩同种液体边距 ≤ 0.5m 时视为连通融合分量。</summary>
        public bool AreMerged(int idxA, int idxB)
        {
            if (idxA < 0 || idxB < 0 || idxA >= _count || idxB >= _count) return false;
            var a = _entries[idxA];
            var b = _entries[idxB];
            if (a.Solid != 0 || b.Solid != 0 || a.MatterCode != b.MatterCode || a.SlotIndex < 0 || b.SlotIndex < 0)
            {
                return false;
            }
            float edgeDist = Vector2.Distance(a.Pos, b.Pos) - (a.Radius + b.Radius);
            return edgeDist <= 0.5f;
        }
    }
}
