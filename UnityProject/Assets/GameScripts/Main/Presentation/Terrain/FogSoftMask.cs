// PL-CAM-02 → production/design/presentation-track/handoff/PL-CAM-02.md
using System;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-CAM-02 迷雾软边（两遍可分离模糊，半径 3 格，0.5s 推进插值）。
    /// 上传全局 _PL_FogSoft 供地形与地物 shader 共用，无任何现役代码接缝。
    /// </summary>
    public sealed class FogSoftMask : IDisposable
    {
        public static readonly int FogSoftTexId = Shader.PropertyToID("_PL_FogSoft");
        public const int BlurRadius = 3;
        public const float BlendDuration = 0.5f;

        private readonly int _size;
        private readonly float[] _src;
        private readonly float[] _tmp;
        private readonly float[] _dst;
        private readonly Color[] _colors;
        private Texture2D _texture;
        private bool _disposed;

        public int Size => _size;
        public int RecomputeCount { get; private set; }
        public float TransitionProgress { get; private set; } = 1f;

        public FogSoftMask(int size = 64)
        {
            _size = Mathf.Clamp(size, 16, 256);
            int n = _size * _size;
            _src = new float[n];
            _tmp = new float[n];
            _dst = new float[n];
            _colors = new Color[n];
            _texture = new Texture2D(_size, _size, TextureFormat.R8, false, true)
            {
                name = "PL_FogSoft",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave,
            };
        }

        public void SetExplored(int x, int z, bool explored)
        {
            if (x < 0 || z < 0 || x >= _size || z >= _size) return;
            _src[z * _size + x] = explored ? 1f : 0f;
        }

        public float GetSoftValue(int x, int z)
        {
            if (x < 0 || z < 0 || x >= _size || z >= _size) return 0f;
            return _dst[z * _size + x];
        }

        public void RecomputeAndUpload()
        {
            RecomputeCount++;
            TransitionProgress = 0f;
            // 水平可分离模糊
            for (int z = 0; z < _size; z++)
            {
                int row = z * _size;
                for (int x = 0; x < _size; x++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    int x0 = Mathf.Max(0, x - BlurRadius);
                    int x1 = Mathf.Min(_size - 1, x + BlurRadius);
                    for (int k = x0; k <= x1; k++) { sum += _src[row + k]; cnt++; }
                    _tmp[row + x] = sum / cnt;
                }
            }
            // 垂直可分离模糊
            for (int z = 0; z < _size; z++)
            {
                int z0 = Mathf.Max(0, z - BlurRadius);
                int z1 = Mathf.Min(_size - 1, z + BlurRadius);
                for (int x = 0; x < _size; x++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int k = z0; k <= z1; k++) { sum += _tmp[k * _size + x]; cnt++; }
                    float v = sum / cnt;
                    _dst[z * _size + x] = v;
                    _colors[z * _size + x] = new Color(v, v, v, 1f);
                }
            }
            if (_texture != null)
            {
                _texture.SetPixels(_colors);
                _texture.Apply(false, false);
                Shader.SetGlobalTexture(FogSoftTexId, _texture);
            }
        }

        public void TickTransition(float dt, bool paused)
        {
            if (paused || TransitionProgress >= 1f) return;
            TransitionProgress = Mathf.Clamp01(TransitionProgress + Mathf.Max(0f, dt) / BlendDuration);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_texture != null)
            {
                UnityEngine.Object.DestroyImmediate(_texture);
                _texture = null;
            }
        }
    }
}
