// PL-INF-03b → production/design/presentation-track/handoff/PL-INF-03b.md
using BinGames.Presentation;
using GameLogic.Campaign;
using GameLogic.Campaign.WorldGen;
using Unity.Collections;
using Unity.Mathematics;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-INF-03b 战役地表采样适配器：组合 WorldGenQuery 与可选微地形（只读，不写任何 sim 状态）。
    /// 焦点移动超过半个窗口时才重烘 SurfaceTile，静止时 0 GC / 0 重烘。
    /// </summary>
    public sealed class CampaignSurfaceSampler
    {
        private int2 _bakedFocus = new int2(int.MinValue, int.MinValue);
        private int _rebakeCount;
        private readonly int _halfWindow;

        public int RebakeCount => _rebakeCount;
        public bool EnableMicroRelief { get; set; }
        public int Seed { get; set; } = 9201;

        public CampaignSurfaceSampler(int halfWindowCells = 32)
        {
            _halfWindow = math.max(8, halfWindowCells);
        }

        public bool NeedsRebake(int2 focusCell)
        {
            if (_bakedFocus.x == int.MinValue) return true;
            return math.abs(focusCell.x - _bakedFocus.x) > _halfWindow / 2
                   || math.abs(focusCell.y - _bakedFocus.y) > _halfWindow / 2;
        }

        public void MarkBaked(int2 focusCell)
        {
            _bakedFocus = focusCell;
            _rebakeCount++;
        }

        public float SampleHeight(float2 xz, bool isWalkable, float cliffHeight = 0f, float structureMask = 0f)
        {
            if (!isWalkable) return cliffHeight;
            if (!EnableMicroRelief) return 0f; // 可走格在微地形关闭时精确为 0
            return MicroRelief.Sample(xz, Seed, 0.10f, 1f, structureMask);
        }

        public void BakeTile(ref SurfaceTile tile, int2 focusCell, int size)
        {
            if (!NeedsRebake(focusCell)) return;
            for (int z = 0; z < size; z++)
            {
                for (int x = 0; x < size; x++)
                {
                    float wx = focusCell.x - size / 2 + x;
                    float wz = focusCell.y - size / 2 + z;
                    tile.Heights[z * size + x] = SampleHeight(new float2(wx, wz), true);
                }
            }
            MarkBaked(focusCell);
        }
    }
}
