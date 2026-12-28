// PL-TER-09 → production/design/presentation-track/handoff/PL-TER-09.md
using System;
using Unity.Collections;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-TER-09 本轨共用件：每格 1 像素 RGBA 全局地面遮罩贴图（_PL_GroundMask / _PL_GroundMaskRect）。
    /// R = 地形码(0~10), G = 污染(0~3), B = 已探索(0/255), A = 设施占用(0/255)。
    /// 供 PL-CAM-02、PL-TER-01、PL-TER-02、PL-TER-04 复用。
    /// </summary>
    public sealed class GroundMaskWindow : IDisposable
    {
        public static readonly int GroundMaskTexId = Shader.PropertyToID("_PL_GroundMask");
        public static readonly int GroundMaskRectId = Shader.PropertyToID("_PL_GroundMaskRect");

        private readonly int _size;
        private readonly Color32[] _pixels;
        private Texture2D _texture;
        private int _originX;
        private int _originZ;
        private bool _dirty = true;
        private bool _disposed;

        public int Size => _size;
        public Texture2D Texture => _texture;
        public int UploadCount { get; private set; }

        public GroundMaskWindow(int size = 160)
        {
            _size = Mathf.Clamp(size, 16, 512);
            _pixels = new Color32[_size * _size];
            _texture = new Texture2D(_size, _size, TextureFormat.RGBA32, false, true)
            {
                name = "PL_GroundMask",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave,
            };
        }

        public void SetWindowOrigin(int originX, int originZ)
        {
            if (_originX != originX || _originZ != originZ)
            {
                _originX = originX;
                _originZ = originZ;
                _dirty = true;
            }
        }

        public void SetCell(int localX, int localZ, byte terrainCode, byte pollution, bool explored, bool occupied)
        {
            if (localX < 0 || localZ < 0 || localX >= _size || localZ >= _size) return;
            int idx = localZ * _size + localX;
            var c = new Color32(terrainCode, pollution, explored ? (byte)255 : (byte)0, occupied ? (byte)255 : (byte)0);
            if (_pixels[idx].r != c.r || _pixels[idx].g != c.g || _pixels[idx].b != c.b || _pixels[idx].a != c.a)
            {
                _pixels[idx] = c;
                _dirty = true;
            }
        }

        public Color32 GetCell(int localX, int localZ)
        {
            if (localX < 0 || localZ < 0 || localX >= _size || localZ >= _size) return default;
            return _pixels[localZ * _size + localX];
        }

        public void UploadIfDirty()
        {
            if (!_dirty || _texture == null) return;
            _dirty = false;
            _texture.SetPixels32(_pixels);
            _texture.Apply(false, false);
            Shader.SetGlobalTexture(GroundMaskTexId, _texture);
            Shader.SetGlobalVector(GroundMaskRectId, new Vector4(_originX, _originZ, _size, _size));
            UploadCount++;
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
