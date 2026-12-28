// PL-LOG-01b → production/design/presentation-track/handoff/PL-LOG-01b.md
using System;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public struct PipeNetFlowState
    {
        public int NetId;
        public float FlowRatio; // 0..1 (DeliveredLpm / CapLpm)
        public bool HasSupply;
        public bool IsBottleneck;
        public float Phase;
        public float DimFactor;
    }

    /// <summary>
    /// PL-LOG-01b 管线流体叠加层（AOT，稳态 0 GC）。
    /// 不改 PipeRenderer / PipeInstanced.shader；按网络汇总流速驱动脉冲相位，断供压暗 30%，瓶颈格琥珀斜纹警示。
    /// </summary>
    public sealed class PipeFlowOverlay
    {
        public const int MaxNetworks = 64;
        public const int MaxLeaksPerFrame = 16;
        public const float FlowRefreshInterval = 0.25f;
        public const float NoSupplyDim = 0.70f;

        private readonly PipeNetFlowState[] _nets = new PipeNetFlowState[MaxNetworks];
        private int _netCount;
        private int _cachedLayoutCount = -1;
        private int _layoutRebuildCount;
        private float _refreshTimer;

        public int NetCount => _netCount;
        public int LayoutRebuildCount => _layoutRebuildCount;
        public bool Enabled { get; set; }

        public void Reset()
        {
            _netCount = 0;
            _cachedLayoutCount = -1;
            _refreshTimer = 0f;
            Array.Clear(_nets, 0, _nets.Length);
        }

        public bool UpdateLayoutIfChanged(int cellCount)
        {
            if (cellCount == _cachedLayoutCount) return false;
            _cachedLayoutCount = cellCount;
            _layoutRebuildCount++;
            return true;
        }

        public void SetNetworkFlow(int index, int netId, float flowRatio, bool hasSupply, bool isBottleneck)
        {
            if (index < 0 || index >= MaxNetworks) return;
            if (index >= _netCount) _netCount = index + 1;
            float phase = _nets[index].Phase;
            _nets[index] = new PipeNetFlowState
            {
                NetId = netId,
                FlowRatio = hasSupply ? math.clamp(flowRatio, 0f, 1f) : 0f,
                HasSupply = hasSupply,
                IsBottleneck = isBottleneck,
                Phase = phase,
                DimFactor = hasSupply ? 1f : NoSupplyDim,
            };
        }

        public void Step(float gameDt)
        {
            if (!Enabled || gameDt <= 0f) return;
            _refreshTimer += gameDt;
            for (int i = 0; i < _netCount; i++)
            {
                if (_nets[i].HasSupply && _nets[i].FlowRatio > 0f)
                {
                    _nets[i].Phase += gameDt * _nets[i].FlowRatio * 2.0f;
                }
            }
        }

        public bool TryGetNet(int index, out PipeNetFlowState state)
        {
            if (index >= 0 && index < _netCount)
            {
                state = _nets[index];
                return true;
            }
            state = default;
            return false;
        }
    }
}
