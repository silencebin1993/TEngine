// PL-MAT-01 → production/design/presentation-track/handoff/PL-MAT-01.md
using System.Collections.Generic;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-MAT-01 逐实例色板参数管理（_Phase 仅允许出生写一次，_PaletteLayer 越界安全钳位至 0）。
    /// </summary>
    public sealed class ArtInstanceParams
    {
        public const string UnsupportedReasonCode = "ART_SHADER_UNSUPPORTED";

        private readonly HashSet<int> _phaseWritten = new HashSet<int>();
        private readonly Dictionary<int, int> _layers = new Dictionary<int, int>();
        public int PhaseWriteCount { get; private set; }
        public int BlockedRewriteCount { get; private set; }
        public int MaxLayers { get; set; } = 9; // 3 变体 × 3 受损

        public bool TryWritePhaseOnce(int instanceId, float phase)
        {
            if (!_phaseWritten.Add(instanceId))
            {
                BlockedRewriteCount++;
                return false;
            }
            PhaseWriteCount++;
            return true;
        }

        public int SetLayerClamped(int instanceId, int layer)
        {
            int safe = (layer < 0 || layer >= MaxLayers) ? 0 : layer;
            _layers[instanceId] = safe;
            return safe;
        }

        public int GetLayer(int instanceId) => _layers.TryGetValue(instanceId, out int l) ? l : 0;

        public void Clear()
        {
            _phaseWritten.Clear();
            _layers.Clear();
            PhaseWriteCount = 0;
            BlockedRewriteCount = 0;
        }
    }
}
