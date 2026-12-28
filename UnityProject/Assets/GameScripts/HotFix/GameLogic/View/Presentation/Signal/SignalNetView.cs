// PL-LOG-01c → production/design/presentation-track/handoff/PL-LOG-01c.md
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public struct SignalLinkEdge
    {
        public int FromIndex;
        public int ToIndex;
        public int HopDepth;
        public bool Connected;
        public float LitAlpha;
    }

    /// <summary>
    /// PL-LOG-01c 信号网络数据流视图：Version 不变 0 重建、数据包由 Parent->子流动、
    /// 静默夜支持 BeginBlackout / EndBlackout 由外向内按跳数熄灭（0.3s/跳）。
    /// </summary>
    public sealed class SignalNetView
    {
        public const float BlackoutSecondsPerHop = 0.3f;

        private readonly List<SignalLinkEdge> _edges = new List<SignalLinkEdge>(64);
        private int _cachedVersion = -1;
        private int _rebuildCount;
        private bool _blackoutActive;
        private double _blackoutStartSec;
        private int _maxHop;
        private float _packetPhase;

        public IReadOnlyList<SignalLinkEdge> Edges => _edges;
        public int EdgeCount => _edges.Count;
        public int RebuildCount => _rebuildCount;
        public bool BlackoutActive => _blackoutActive;
        public float PacketPhase => _packetPhase;

        public void SyncTopology(int version, IReadOnlyList<(int parentIdx, bool connected)> nodes)
        {
            if (version == _cachedVersion) return;
            _cachedVersion = version;
            _rebuildCount++;
            _edges.Clear();
            _maxHop = 0;
            for (int i = 0; i < nodes.Count; i++)
            {
                int p = nodes[i].parentIdx;
                if (p < 0 || !nodes[i].connected) continue;
                int hop = ComputeHop(nodes, i);
                if (hop > _maxHop) _maxHop = hop;
                _edges.Add(new SignalLinkEdge
                {
                    FromIndex = p,
                    ToIndex = i,
                    HopDepth = hop,
                    Connected = true,
                    LitAlpha = 1f,
                });
            }
        }

        public void BeginBlackout(double gameSeconds)
        {
            _blackoutActive = true;
            _blackoutStartSec = gameSeconds;
        }

        public void EndBlackout()
        {
            _blackoutActive = false;
            for (int i = 0; i < _edges.Count; i++)
            {
                SignalLinkEdge e = _edges[i];
                e.LitAlpha = 1f;
                _edges[i] = e;
            }
        }

        public void Step(float gameDt, double gameSeconds)
        {
            if (gameDt > 0f && !_blackoutActive)
            {
                _packetPhase += gameDt;
            }
            if (!_blackoutActive) return;
            float elapsed = (float)System.Math.Max(0.0, gameSeconds - _blackoutStartSec);
            for (int i = 0; i < _edges.Count; i++)
            {
                SignalLinkEdge e = _edges[i];
                // 外先内后：hop 最大先熄灭
                float order = (_maxHop - e.HopDepth) * BlackoutSecondsPerHop;
                e.LitAlpha = elapsed >= order ? 0f : Mathf.Clamp01(1f - (elapsed - order + BlackoutSecondsPerHop) / BlackoutSecondsPerHop);
                _edges[i] = e;
            }
        }

        private static int ComputeHop(IReadOnlyList<(int parentIdx, bool connected)> nodes, int idx)
        {
            int hop = 0;
            int cur = idx;
            for (int guard = 0; guard < 64; guard++)
            {
                int p = nodes[cur].parentIdx;
                if (p < 0 || p >= nodes.Count) break;
                cur = p;
                hop++;
            }
            return hop;
        }
    }
}
