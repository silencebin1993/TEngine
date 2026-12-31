using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 34x34 RGBA8 双层 Texture2DArray 池（400 片共约 3.7 MB VRAM）：
    /// 1) ControlArray：强制 Linear + FilterMode.Point + Clamp，供 PlanetGroundV6 手动 4 角 LOAD_TEXTURE2D_ARRAY 读取位打包控制码；
    /// 2) BlendArray：并行 34x34 Linear + FilterMode.Bilinear + Clamp，存储连续平滑权重（r=roadMask, g=jungleW, b=meadowW, a=featureSoft），
    ///    100% 消除 1m 道路锯齿与生态/矿脉硬切，同时严守 SRP Batcher 零 MPB。
    /// </summary>
    public sealed class TerrainV6ControlTexPool : IDisposable
    {
        public const int ControlResolution = 34;
        // 对齐 21x21 最大视距窗口（radius=10 -> 441 块），杜绝外圈丢 slice
        public const int DefaultSliceCapacity = 441;

        private readonly int _capacity;
        private readonly Stack<int> _freeSlices;
        private readonly Dictionary<long, int> _chunkToSlice;
        private readonly Color32[] _fallbackBlendScratch = new Color32[ControlResolution * ControlResolution];
        private readonly Color32[][] _sliceControlCopies;
        private readonly Color32[][] _sliceBlendCopies;
        private readonly bool[] _sliceDirtyFlags;
        private readonly List<int> _dirtySlices = new List<int>(32);
        private readonly bool _useCopyTexture;
        private Texture2D _stagingControl;
        private Texture2D _stagingBlend;
        private Texture2DArray _array;
        private Texture2DArray _blendArray;
        private int _batchDepth;
        private bool _controlDirty;
        private bool _blendDirty;
        private bool _disposed;

        public Texture2DArray ControlArray => _array;
        public Texture2DArray BlendArray => _blendArray;
        public int Capacity => _capacity;
        public int ActiveCount => _chunkToSlice.Count;
        public bool IsBatching => _batchDepth > 0;

        public TerrainV6ControlTexPool(int capacity = DefaultSliceCapacity)
        {
            _capacity = capacity < 16 ? 16 : capacity;
            _freeSlices = new Stack<int>(_capacity);
            for (int i = _capacity - 1; i >= 0; i--)
            {
                _freeSlices.Push(i);
            }
            _chunkToSlice = new Dictionary<long, int>(_capacity);
            _sliceControlCopies = new Color32[_capacity][];
            _sliceBlendCopies = new Color32[_capacity][];
            _sliceDirtyFlags = new bool[_capacity];
            const UnityEngine.Rendering.CopyTextureSupport reqCopyFlags =
                UnityEngine.Rendering.CopyTextureSupport.Basic | UnityEngine.Rendering.CopyTextureSupport.DifferentTypes;
            _useCopyTexture = SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null &&
                              (SystemInfo.copyTextureSupport & reqCopyFlags) == reqCopyFlags;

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
            _blendArray = new Texture2DArray(
                ControlResolution,
                ControlResolution,
                _capacity,
                GraphicsFormat.R8G8B8A8_UNorm,
                TextureCreationFlags.None,
                1)
            {
                name = "TerrainV6_BlendTexArray",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0,
            };

            if (_useCopyTexture)
            {
                // 立即创建 GPU 端 Texture2DArray 对象并释放 3.7MB CPU 副本（CopyTexture 路径不再调 _array.SetPixels32）
                _array.Apply(false, true);
                _blendArray.Apply(false, true);

                _stagingControl = new Texture2D(ControlResolution, ControlResolution, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.None)
                {
                    name = "TerrainV6_ControlStaging",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                };
                _stagingBlend = new Texture2D(ControlResolution, ControlResolution, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.None)
                {
                    name = "TerrainV6_BlendStaging",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                };
            }
        }

        /// <summary>开启控制图/权重图批处理模式：期间只记录脏切片，结束时调用 FlushDirty 增量拷贝至 GPU。</summary>
        public void BeginBatch()
        {
            if (_disposed) return;
            _batchDepth++;
        }

        /// <summary>结束批处理（或强制刷盘）并将脏切片增量拷贝至 GPU（避免整组 400 片 3.7MB Texture2DArray.Apply 尖刺）。</summary>
        public void FlushDirty()
        {
            if (_disposed) return;
            if (_batchDepth > 0)
            {
                _batchDepth--;
                if (_batchDepth > 0) return;
            }
            if (_useCopyTexture && _stagingControl != null && _stagingBlend != null && _dirtySlices.Count > 0)
            {
                for (int i = 0; i < _dirtySlices.Count; i++)
                {
                    int slice = _dirtySlices[i];
                    _sliceDirtyFlags[slice] = false;
                    Color32[] cPx = _sliceControlCopies[slice];
                    Color32[] bPx = _sliceBlendCopies[slice];
                    if (cPx != null && _array != null)
                    {
                        _stagingControl.SetPixels32(cPx);
                        _stagingControl.Apply(false, false);
                        Graphics.CopyTexture(_stagingControl, 0, 0, _array, slice, 0);
                    }
                    if (bPx != null && _blendArray != null)
                    {
                        _stagingBlend.SetPixels32(bPx);
                        _stagingBlend.Apply(false, false);
                        Graphics.CopyTexture(_stagingBlend, 0, 0, _blendArray, slice, 0);
                    }
                }
                _dirtySlices.Clear();
                _controlDirty = false;
                _blendDirty = false;
                return;
            }

            if (_controlDirty && _array != null)
            {
                _array.Apply(false, false);
                _controlDirty = false;
            }
            if (_blendDirty && _blendArray != null)
            {
                _blendArray.Apply(false, false);
                _blendDirty = false;
            }
        }

        /// <summary>向后兼容 3 参入口：未提供连续权重图时自动从控制图推导兜底权重并上传。</summary>
        public bool TryAcquireOrUpdate(long chunkKey, Color32[] pixels34, out int sliceIndex)
        {
            return TryAcquireOrUpdate(chunkKey, pixels34, null, out sliceIndex);
        }

        /// <summary>同时上传 34x34 Point 控制图与 34x34 Bilinear 连续平滑权重图（共享同一 sliceIndex）。</summary>
        public bool TryAcquireOrUpdate(long chunkKey, Color32[] pixels34, Color32[] blendPixels34, out int sliceIndex)
        {
            sliceIndex = -1;
            const int expectedLen = ControlResolution * ControlResolution;
            if (_disposed || pixels34 == null || pixels34.Length != expectedLen)
            {
                return false;
            }
            if (!_chunkToSlice.TryGetValue(chunkKey, out sliceIndex))
            {
                if (_freeSlices.Count == 0) return false;
                sliceIndex = _freeSlices.Pop();
                _chunkToSlice[chunkKey] = sliceIndex;
            }

            Color32[] blendSrc = blendPixels34;
            if (blendSrc == null || blendSrc.Length != expectedLen)
            {
                BuildFallbackBlendFromControl(pixels34, _fallbackBlendScratch);
                blendSrc = _fallbackBlendScratch;
            }

            if (_useCopyTexture && _stagingControl != null && _stagingBlend != null)
            {
                if (_batchDepth > 0)
                {
                    if (_sliceControlCopies[sliceIndex] == null) _sliceControlCopies[sliceIndex] = new Color32[expectedLen];
                    if (_sliceBlendCopies[sliceIndex] == null) _sliceBlendCopies[sliceIndex] = new Color32[expectedLen];
                    Array.Copy(pixels34, _sliceControlCopies[sliceIndex], expectedLen);
                    Array.Copy(blendSrc, _sliceBlendCopies[sliceIndex], expectedLen);
                    if (!_sliceDirtyFlags[sliceIndex])
                    {
                        _sliceDirtyFlags[sliceIndex] = true;
                        _dirtySlices.Add(sliceIndex);
                    }
                    _controlDirty = true;
                    _blendDirty = true;
                }
                else
                {
                    _stagingControl.SetPixels32(pixels34);
                    _stagingControl.Apply(false, false);
                    Graphics.CopyTexture(_stagingControl, 0, 0, _array, sliceIndex, 0);

                    _stagingBlend.SetPixels32(blendSrc);
                    _stagingBlend.Apply(false, false);
                    Graphics.CopyTexture(_stagingBlend, 0, 0, _blendArray, sliceIndex, 0);
                }
                return true;
            }

            _array.SetPixels32(pixels34, sliceIndex, 0);
            _blendArray.SetPixels32(blendSrc, sliceIndex, 0);

            if (_batchDepth > 0)
            {
                _controlDirty = true;
                _blendDirty = true;
            }
            else
            {
                _array.Apply(false, false);
                _blendArray.Apply(false, false);
            }
            return true;
        }

        private static void BuildFallbackBlendFromControl(Color32[] ctrl34, Color32[] dst34)
        {
            for (int i = 0; i < ctrl34.Length; i++)
            {
                Color32 c = ctrl34[i];
                int code = c.r & 31;
                int biome = c.g & 15;
                byte road = (byte)(code == 16 ? 255 : 0);
                byte jungle = (byte)(biome == 8 ? 255 : 0);
                byte meadow = (byte)(biome == 9 ? 255 : 0);
                byte feat = (byte)((code == 2 || code == 3 || code == 4 || code == 5) ? 230 : 0);
                dst34[i] = new Color32(road, jungle, meadow, feat);
            }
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
            _batchDepth = 0;
            _controlDirty = false;
            _blendDirty = false;
            _dirtySlices.Clear();
            _chunkToSlice.Clear();
            _freeSlices.Clear();
            if (_stagingControl != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_stagingControl);
                else UnityEngine.Object.DestroyImmediate(_stagingControl);
                _stagingControl = null;
            }
            if (_stagingBlend != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_stagingBlend);
                else UnityEngine.Object.DestroyImmediate(_stagingBlend);
                _stagingBlend = null;
            }
            if (_array != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_array);
                else UnityEngine.Object.DestroyImmediate(_array);
                _array = null;
            }
            if (_blendArray != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_blendArray);
                else UnityEngine.Object.DestroyImmediate(_blendArray);
                _blendArray = null;
            }
        }
    }
}
