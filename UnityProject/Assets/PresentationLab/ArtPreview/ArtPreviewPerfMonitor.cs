#if UNITY_EDITOR
using System;
using Unity.Profiling;
using UnityEngine;

namespace BinGames.PresentationLab.ArtPreview
{
    /// <summary>
    /// 实时渲染与帧率性能采集器，封装 ProfilerRecorder 与 120 帧滑动窗口统计。
    /// </summary>
    public sealed class ArtPreviewPerfMonitor : IDisposable
    {
        private const int HistoryCapacity = 120;

        private ProfilerRecorder _drawCalls;
        private ProfilerRecorder _setPassCalls;
        private ProfilerRecorder _batches;
        private ProfilerRecorder _triangles;
        private ProfilerRecorder _vertices;
        private ProfilerRecorder _shadowCasters;
        private ProfilerRecorder _mainThread;

        private readonly float[] _dtHistory = new float[HistoryCapacity];
        private readonly float[] _sortedBuffer = new float[HistoryCapacity];
        private int _dtHead;
        private int _dtCount;
        private bool _started;

        public float CurrentFps { get; private set; }
        public float AvgFps { get; private set; }
        public float OnePercentLowFps { get; private set; }
        public float FrameTimeMs { get; private set; }
        public float MainThreadMs { get; private set; }

        public long DrawCalls => _drawCalls.Valid ? _drawCalls.LastValue : 0;
        public long SetPassCalls => _setPassCalls.Valid ? _setPassCalls.LastValue : 0;
        public long Batches => _batches.Valid ? _batches.LastValue : 0;
        public long Triangles => _triangles.Valid ? _triangles.LastValue : 0;
        public long Vertices => _vertices.Valid ? _vertices.LastValue : 0;
        public long ShadowCasters => _shadowCasters.Valid ? _shadowCasters.LastValue : 0;

        /// <summary>
        /// 启动所有渲染与主线程计时器。
        /// </summary>
        public void Start()
        {
            if (_started)
            {
                return;
            }

            _drawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            _setPassCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            _batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
            _triangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
            _vertices = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Vertices Count");
            _shadowCasters = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Shadow Casters Count");
            _mainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 15);
            _started = true;
        }

        /// <summary>
        /// 重置滑动帧率窗口（切换测试规模或渲染路径后调用）。
        /// </summary>
        public void ResetHistory()
        {
            _dtHead = 0;
            _dtCount = 0;
            CurrentFps = 0f;
            AvgFps = 0f;
            OnePercentLowFps = 0f;
            FrameTimeMs = 0f;
        }

        /// <summary>
        /// 每帧采样帧耗与 Profiler 计数器。
        /// </summary>
        public void Sample(float unscaledDeltaTime)
        {
            if (!_started)
            {
                Start();
            }

            float dt = Mathf.Clamp(unscaledDeltaTime, 0.0001f, 0.5f);
            _dtHistory[_dtHead] = dt;
            _dtHead = (_dtHead + 1) % HistoryCapacity;
            if (_dtCount < HistoryCapacity)
            {
                _dtCount++;
            }

            FrameTimeMs = dt * 1000f;
            CurrentFps = 1f / dt;

            double sum = 0.0;
            for (int i = 0; i < _dtCount; i++)
            {
                float v = _dtHistory[i];
                _sortedBuffer[i] = v;
                sum += v;
            }

            float avgDt = (float)(sum / Mathf.Max(1, _dtCount));
            AvgFps = avgDt > 0f ? 1f / avgDt : 0f;

            Array.Sort(_sortedBuffer, 0, _dtCount);
            int lowIdx = Mathf.Clamp(Mathf.FloorToInt(_dtCount * 0.99f), 0, Mathf.Max(0, _dtCount - 1));
            float lowDt = _dtCount > 0 ? _sortedBuffer[lowIdx] : dt;
            OnePercentLowFps = lowDt > 0f ? 1f / lowDt : 0f;

            MainThreadMs = _mainThread.Valid ? (float)(_mainThread.LastValue * 1e-6) : FrameTimeMs;
        }

        /// <summary>
        /// 构建结构化单行性能快照文本，便于日志对比。
        /// </summary>
        public string BuildSnapshotReport(string tag)
        {
            return $"[ArtPreviewPerf] {tag} | FPS={CurrentFps:F1} (Avg={AvgFps:F1}, 1%Low={OnePercentLowFps:F1}) | " +
                   $"Frame={FrameTimeMs:F2}ms Main={MainThreadMs:F2}ms | " +
                   $"DrawCalls={DrawCalls} Batches={Batches} SetPass={SetPassCalls} " +
                   $"Tris={Triangles:N0} Verts={Vertices:N0} ShadowCasters={ShadowCasters}";
        }

        public void Dispose()
        {
            if (!_started)
            {
                return;
            }

            _drawCalls.Dispose();
            _setPassCalls.Dispose();
            _batches.Dispose();
            _triangles.Dispose();
            _vertices.Dispose();
            _shadowCasters.Dispose();
            _mainThread.Dispose();
            _started = false;
        }
    }
}
#endif
