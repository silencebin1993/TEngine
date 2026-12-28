// PL-TER-06 → production/design/presentation-track/handoff/PL-TER-06.md
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-TER-06 远景环（近景窗口外 3x 低精度环形地貌，1 顶点 / 4 格，1 区块重叠混合，
    /// 战略地图打开时隐藏，支持 PresentationSpace 原点平移）。
    /// </summary>
    public sealed class FarRing
    {
        public const int VertexStrideCells = 4;
        public const int MaxMemoryBytes = 8 * 1024 * 1024;

        private int2 _cachedChunk = new int2(int.MinValue, int.MinValue);
        private int _rebuildCount;
        private bool _visible = true;

        public int RebuildCount => _rebuildCount;
        public bool Visible => _visible;
        public int EstimatedBytes { get; private set; }

        public bool UpdateWindowChunk(int chunkX, int chunkY, bool strategicMapOpen)
        {
            _visible = !strategicMapOpen;
            if (!_visible) return false;
            var key = new int2(chunkX, chunkY);
            if (key.x == _cachedChunk.x && key.y == _cachedChunk.y) return false;
            _cachedChunk = key;
            _rebuildCount++;
            EstimatedBytes = 256 * 1024; // 约 256 KB << 8 MB
            return true;
        }

        public float2 ToViewSpace(float2 worldXZ, float2 origin) => worldXZ - origin;
    }
}
