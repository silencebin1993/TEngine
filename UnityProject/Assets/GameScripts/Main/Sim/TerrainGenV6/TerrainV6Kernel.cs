using System;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 AOT 固定 8 槽位 Job Slot Ring（消灭每任务 Allocator.Persistent 反复分配与托管装箱）
    /// 与解析步进 DDA 射线拾取内核（0 MeshCollider）。
    /// </summary>
    public sealed class TerrainV6Kernel : IDisposable
    {
        private struct SlotBuffer
        {
            public bool InUse;
            public int ChunkX;
            public int ChunkY;
            public JobHandle Handle;
            public NativeArray<byte> Terrain;
            public NativeArray<byte> Hazard;
            public NativeArray<ChunkSemanticCell> Semantic;
            public NativeArray<Color32> Control34;
        }

        private readonly SlotBuffer[] _slots;
        private bool _disposed;

        public TerrainV6Kernel(int slotCount = TerrainV6Const.JobRingSlots)
        {
            int count = slotCount < 1 ? 1 : slotCount;
            _slots = new SlotBuffer[count];
            for (int i = 0; i < count; i++)
            {
                _slots[i] = new SlotBuffer
                {
                    Terrain = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent),
                    Hazard = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent),
                    Semantic = new NativeArray<ChunkSemanticCell>(TerrainV6Const.ChunkCells, Allocator.Persistent),
                    Control34 = new NativeArray<Color32>(TerrainV6Const.ControlCells, Allocator.Persistent),
                };
            }
        }

        public int TryScheduleChunk(TerrainV6MacroPlan plan, int cx, int cy)
        {
            if (_disposed || plan == null || !plan.IsCreated) return -1;
            int freeSlot = -1;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (!_slots[i].InUse)
                {
                    freeSlot = i;
                    break;
                }
            }
            if (freeSlot < 0) return -1;

            BuildJob(plan, cx, cy, freeSlot, out JobGenerateChunkV6 job);
            _slots[freeSlot].InUse = true;
            _slots[freeSlot].ChunkX = cx;
            _slots[freeSlot].ChunkY = cy;
            _slots[freeSlot].Handle = job.Schedule();
            return freeSlot;
        }

        public bool IsSlotCompleted(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length || !_slots[slotIndex].InUse) return false;
            return _slots[slotIndex].Handle.IsCompleted;
        }

        public void CompleteSlot(
            int slotIndex,
            byte[] dstTerrain,
            byte[] dstHazard,
            ChunkSemanticCell[] dstSemantic,
            Color32[] dstControl34)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length || !_slots[slotIndex].InUse) return;
            _slots[slotIndex].Handle.Complete();

            if (dstTerrain != null) _slots[slotIndex].Terrain.CopyTo(dstTerrain);
            if (dstHazard != null) _slots[slotIndex].Hazard.CopyTo(dstHazard);
            if (dstSemantic != null) _slots[slotIndex].Semantic.CopyTo(dstSemantic);
            if (dstControl34 != null) _slots[slotIndex].Control34.CopyTo(dstControl34);

            _slots[slotIndex].InUse = false;
        }

        /// <summary>同步生成单个 Chunk（与异步工作线程结果逐字节一致）。</summary>
        public void GenerateChunkImmediate(
            TerrainV6MacroPlan plan,
            int cx,
            int cy,
            byte[] dstTerrain,
            byte[] dstHazard,
            ChunkSemanticCell[] dstSemantic,
            Color32[] dstControl34)
        {
            if (_disposed || plan == null || !plan.IsCreated) return;
            int slot = 0;
            if (_slots[slot].InUse)
            {
                _slots[slot].Handle.Complete();
                _slots[slot].InUse = false;
            }
            BuildJob(plan, cx, cy, slot, out JobGenerateChunkV6 job);
            job.Run();

            if (dstTerrain != null) _slots[slot].Terrain.CopyTo(dstTerrain);
            if (dstHazard != null) _slots[slot].Hazard.CopyTo(dstHazard);
            if (dstSemantic != null) _slots[slot].Semantic.CopyTo(dstSemantic);
            if (dstControl34 != null) _slots[slot].Control34.CopyTo(dstControl34);
        }

        private void BuildJob(TerrainV6MacroPlan plan, int cx, int cy, int slotIndex, out JobGenerateChunkV6 job)
        {
            int hasOcean = 0;
            MacroZoneV6 oceanZone = default;
            for (int i = 0; i < plan.Zones.Length; i++)
            {
                if (plan.Zones[i].Kind == MacroZoneKind.OceanSector)
                {
                    hasOcean = 1;
                    oceanZone = plan.Zones[i];
                    break;
                }
            }

            job = new JobGenerateChunkV6
            {
                Planet = plan.Planet,
                PlanetSeed = plan.PlanetSeed,
                ChunkX = cx,
                ChunkY = cy,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                Biomes = plan.Biomes,
                RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                OutTerrain = _slots[slotIndex].Terrain,
                OutHazard = _slots[slotIndex].Hazard,
                OutSemantic = _slots[slotIndex].Semantic,
                OutControlPixels34 = _slots[slotIndex].Control34,
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].InUse)
                {
                    _slots[i].Handle.Complete();
                    _slots[i].InUse = false;
                }
                if (_slots[i].Terrain.IsCreated) _slots[i].Terrain.Dispose();
                if (_slots[i].Hazard.IsCreated) _slots[i].Hazard.Dispose();
                if (_slots[i].Semantic.IsCreated) _slots[i].Semantic.Dispose();
                if (_slots[i].Control34.IsCreated) _slots[i].Control34.Dispose();
            }
        }
    }

    /// <summary>
    /// 零 MeshCollider 解析高度射线步进拾取（与 JobBuildTerrainMeshV6 共用 TerrainV6Height.DecodeCellHeight）。
    /// </summary>
    public static class TerrainV6Raycast
    {
        public delegate bool CellSampler(int wx, int wy, out byte terrainCode, out byte heightTierAndRelief);

        public static bool Raycast(
            Vector3 origin,
            Vector3 direction,
            float maxDistance,
            CellSampler sampler,
            out int hitCellX,
            out int hitCellY,
            out Vector3 hitPoint)
        {
            hitCellX = 0;
            hitCellY = 0;
            hitPoint = Vector3.zero;
            if (sampler == null || direction.sqrMagnitude < 1e-6f) return false;

            Vector3 dir = direction.normalized;
            const float step = 0.25f;
            int maxSteps = Mathf.CeilToInt(maxDistance / step);
            for (int i = 0; i <= maxSteps; i++)
            {
                float t = i * step;
                Vector3 p = origin + dir * t;
                int cx = Mathf.FloorToInt(p.x);
                int cy = Mathf.FloorToInt(p.z);
                if (!sampler(cx, cy, out byte code, out byte hByte)) continue;
                float groundY = TerrainV6Height.DecodeCellHeight(code, hByte);
                if (p.y <= groundY)
                {
                    hitCellX = cx;
                    hitCellY = cy;
                    hitPoint = new Vector3(p.x, groundY, p.z);
                    return true;
                }
            }
            return false;
        }
    }
}
