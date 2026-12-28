// PL-PERF-01 → production/design/presentation-track/handoff/PL-PERF-01.md
using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-PERF-01 大规模实例化批量渲染器（AOT + Burst 填矩阵 + Graphics.RenderMeshInstanced）。
    /// 与实体命中盒 GameObject 碰撞体共存，确保点选/框选/悬停 100% 等价且稳态 0 GC。
    /// </summary>
    public sealed class BatchedViewRenderer : IDisposable
    {
        public const int MaxBatchInstances = 1023;

        private NativeArray<float3> _positions;
        private NativeArray<quaternion> _rotations;
        private NativeArray<float3> _scales;
        private NativeArray<Matrix4x4> _matrices;
        private readonly Matrix4x4[] _uploadBuffer = new Matrix4x4[MaxBatchInstances];
        private int _count;
        private int _capacity;
        private bool _disposed;

        public int Count => _count;
        public int Capacity => _capacity;
        public int LastDrawCalls { get; private set; }

        public BatchedViewRenderer(int capacity = 1024)
        {
            _capacity = math.max(16, capacity);
            _positions = new NativeArray<float3>(_capacity, Allocator.Persistent);
            _rotations = new NativeArray<quaternion>(_capacity, Allocator.Persistent);
            _scales = new NativeArray<float3>(_capacity, Allocator.Persistent);
            _matrices = new NativeArray<Matrix4x4>(_capacity, Allocator.Persistent);
        }

        public void Clear() => _count = 0;

        public void Add(float3 pos, quaternion rot, float3 scale)
        {
            if (_count >= _capacity) return;
            _positions[_count] = pos;
            _rotations[_count] = rot;
            _scales[_count] = scale;
            _count++;
        }

        public void BuildMatrices()
        {
            if (_count <= 0) return;
            var job = new BuildTrsJob
            {
                Positions = _positions,
                Rotations = _rotations,
                Scales = _scales,
                Matrices = _matrices,
            };
            job.Schedule(_count, 64).Complete();
        }

        public Matrix4x4 GetMatrix(int index) => index >= 0 && index < _count ? _matrices[index] : Matrix4x4.identity;

        public void Draw(Mesh mesh, Material material, Camera cam)
        {
            LastDrawCalls = 0;
            if (mesh == null || material == null || _count <= 0 || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                return;
            }
            var rp = new RenderParams(material)
            {
                camera = cam,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
            };
            int offset = 0;
            while (offset < _count)
            {
                int batch = math.min(MaxBatchInstances, _count - offset);
                for (int i = 0; i < batch; i++)
                {
                    _uploadBuffer[i] = _matrices[offset + i];
                }
                Graphics.RenderMeshInstanced(rp, mesh, 0, _uploadBuffer, batch);
                LastDrawCalls++;
                offset += batch;
            }
        }

        [BurstCompile]
        private struct BuildTrsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<quaternion> Rotations;
            [ReadOnly] public NativeArray<float3> Scales;
            [WriteOnly] public NativeArray<Matrix4x4> Matrices;

            public void Execute(int i)
            {
                Matrices[i] = float4x4.TRS(Positions[i], Rotations[i], Scales[i]);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_positions.IsCreated) _positions.Dispose();
            if (_rotations.IsCreated) _rotations.Dispose();
            if (_scales.IsCreated) _scales.Dispose();
            if (_matrices.IsCreated) _matrices.Dispose();
        }
    }
}
