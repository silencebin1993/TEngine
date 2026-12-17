using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 34x34 RGBA8 控制图 Texture2DArray 池（400 片 ≈ 1.8 MB VRAM）。
    /// 强制 Linear (sRGB=false) + FilterMode.Point + Clamp + 无 MipMap，
    /// 由 PlanetGround.shader 手动 4 角 LOAD_TEXTURE2D_ARRAY 读取，杜绝硬件 Bilinear 破坏位打包。
    /// </summary>
    public sealed class TerrainV6ControlTexPool : IDisposable
    {
        public const int ControlResolution = 34;
        public const int DefaultSliceCapacity = 400;

        private readonly int _capacity;
        private readonly Stack<int> _freeSlices;
        private readonly Dictionary<long, int> _chunkToSlice;
        private Texture2DArray _array;
        private bool _disposed;

        public Texture2DArray ControlArray => _array;
        public int Capacity => _capacity;
        public int ActiveCount => _chunkToSlice.Count;

        public TerrainV6ControlTexPool(int capacity = DefaultSliceCapacity)
        {
            _capacity = capacity < 16 ? 16 : capacity;
            _freeSlices = new Stack<int>(_capacity);
            for (int i = _capacity - 1; i >= 0; i--)
            {
                _freeSlices.Push(i);
            }
            _chunkToSlice = new Dictionary<long, int>(_capacity);
            _array = new Texture2DArray(
                ControlResolution,
                ControlResolution,
                _capacity,
                GraphicsFormat.R8G8B8A8_UNorm,
                TextureCreationFlags.None,
                1)
            {
                name = "TerrainV6_ControlTexArray",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0,
            };
        }

        public bool TryAcquireOrUpdate(long chunkKey, Color32[] pixels34, out int sliceIndex)
        {
            sliceIndex = -1;
            if (_disposed || pixels34 == null || pixels34.Length != ControlResolution * ControlResolution)
            {
                return false;
            }
            if (!_chunkToSlice.TryGetValue(chunkKey, out sliceIndex))
            {
                if (_freeSlices.Count == 0) return false;
                sliceIndex = _freeSlices.Pop();
                _chunkToSlice[chunkKey] = sliceIndex;
            }
            _array.SetPixels32(pixels34, sliceIndex, 0);
            _array.Apply(false, false);
            return true;
        }

        public void Release(long chunkKey)
        {
            if (_disposed) return;
            if (_chunkToSlice.TryGetValue(chunkKey, out int sliceIndex))
            {
                _chunkToSlice.Remove(chunkKey);
                _freeSlices.Push(sliceIndex);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _chunkToSlice.Clear();
            _freeSlices.Clear();
            if (_array != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_array);
                else UnityEngine.Object.DestroyImmediate(_array);
                _array = null;
            }
        }
    }
}
