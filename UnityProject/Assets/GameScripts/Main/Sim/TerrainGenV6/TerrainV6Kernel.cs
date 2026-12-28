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
            public NativeArray<Color32> Blend34;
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
                    Blend34 = new NativeArray<Color32>(TerrainV6Const.ControlCells, Allocator.Persistent),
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
            CompleteSlot(slotIndex, dstTerrain, dstHazard, dstSemantic, dstControl34, null);
        }

        public void CompleteSlot(
            int slotIndex,
            byte[] dstTerrain,
            byte[] dstHazard,
            ChunkSemanticCell[] dstSemantic,
            Color32[] dstControl34,
            Color32[] dstBlend34)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length || !_slots[slotIndex].InUse) return;
            _slots[slotIndex].Handle.Complete();

            if (dstTerrain != null) _slots[slotIndex].Terrain.CopyTo(dstTerrain);
            if (dstHazard != null) _slots[slotIndex].Hazard.CopyTo(dstHazard);
            if (dstSemantic != null) _slots[slotIndex].Semantic.CopyTo(dstSemantic);
            if (dstControl34 != null) _slots[slotIndex].Control34.CopyTo(dstControl34);
            if (dstBlend34 != null) _slots[slotIndex].Blend34.CopyTo(dstBlend34);

            _slots[slotIndex].InUse = false;
        }

        /// <summary>同步生成单个 Chunk（兼容旧 7 参签名，与异步工作线程结果逐字节一致）。</summary>
        public void GenerateChunkImmediate(
            TerrainV6MacroPlan plan,
            int cx,
            int cy,
            byte[] dstTerrain,
            byte[] dstHazard,
            ChunkSemanticCell[] dstSemantic,
            Color32[] dstControl34)
        {
            GenerateChunkImmediate(plan, cx, cy, dstTerrain, dstHazard, dstSemantic, dstControl34, null);
        }

        /// <summary>同步生成单个 Chunk 并输出 34x34 双线性连续权重图 dstBlend34。</summary>
        public void GenerateChunkImmediate(
            TerrainV6MacroPlan plan,
            int cx,
            int cy,
            byte[] dstTerrain,
            byte[] dstHazard,
            ChunkSemanticCell[] dstSemantic,
            Color32[] dstControl34,
            Color32[] dstBlend34)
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
            if (dstBlend34 != null) _slots[slot].Blend34.CopyTo(dstBlend34);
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
                OutBlendPixels34 = _slots[slotIndex].Blend34,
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
                if (_slots[i].Blend34.IsCreated) _slots[i].Blend34.Dispose();
            }
        }
    }

    /// <summary>
    /// 零 MeshCollider 2D Amanatides-Woo 格网 DDA + 连续起伏地形射线拾取（0 MeshCollider，精度 &lt; 1cm）。
    /// </summary>
    public static class TerrainV6Raycast
    {
        public delegate bool CellSampler(int wx, int wy, out byte terrainCode, out byte heightTierAndRelief);

        /// <summary>直接对唯一真源 TerrainV6ContinuousField 执行高精度连续射线拾取（无 MeshCollider）。</summary>
        public static bool RaycastContinuous(
            Vector3 origin,
            Vector3 direction,
            float maxDistance,
            TerrainV6MacroPlan plan,
            out int hitCellX,
            out int hitCellY,
            out Vector3 hitPoint)
        {
            hitCellX = 0;
            hitCellY = 0;
            hitPoint = Vector3.zero;
            if (plan == null || !plan.IsCreated || maxDistance <= 0f || direction.sqrMagnitude < 1e-6f) return false;

            Vector3 dir = direction.normalized;
            float step = 0.75f;
            float prevT = 0f;
            Vector3 prevP = origin;
            float prevDiff = prevP.y - TerrainV6ContinuousField.SampleHeight(plan, prevP.x, prevP.z);

            if (prevDiff <= 0f)
            {
                float gy = TerrainV6ContinuousField.SampleHeight(plan, origin.x, origin.z);
                hitCellX = Mathf.FloorToInt(origin.x);
                hitCellY = Mathf.FloorToInt(origin.z);
                hitPoint = new Vector3(origin.x, gy, origin.z);
                return true;
            }

            // 垂直向下射线直接 O(1) 精确命中
            if (Mathf.Abs(dir.x) < 1e-5f && Mathf.Abs(dir.z) < 1e-5f)
            {
                if (dir.y >= -1e-6f) return false;
                float gy = TerrainV6ContinuousField.SampleHeight(plan, origin.x, origin.z);
                float tHit = (gy - origin.y) / dir.y;
                if (tHit < 0f || tHit > maxDistance) return false;
                hitCellX = Mathf.FloorToInt(origin.x);
                hitCellY = Mathf.FloorToInt(origin.z);
                hitPoint = new Vector3(origin.x, gy, origin.z);
                return true;
            }

            for (float t = step; t <= maxDistance + step; t += step)
            {
                float curT = Mathf.Min(t, maxDistance);
                Vector3 p = origin + dir * curT;
                float diff = p.y - TerrainV6ContinuousField.SampleHeight(plan, p.x, p.z);
                if (diff <= 0f)
                {
                    float lo = prevT;
                    float hi = curT;
                    for (int b = 0; b < 8; b++)
                    {
                        float mid = 0.5f * (lo + hi);
                        Vector3 pm = origin + dir * mid;
                        float dm = pm.y - TerrainV6ContinuousField.SampleHeight(plan, pm.x, pm.z);
                        if (dm <= 0f) hi = mid;
                        else lo = mid;
                    }
                    Vector3 pHit = origin + dir * hi;
                    float yExact = TerrainV6ContinuousField.SampleHeight(plan, pHit.x, pHit.z);
                    hitCellX = Mathf.FloorToInt(pHit.x);
                    hitCellY = Mathf.FloorToInt(pHit.z);
                    hitPoint = new Vector3(pHit.x, yExact, pHit.z);
                    return true;
                }
                prevT = curT;
                if (curT >= maxDistance) break;
            }

            return false;
        }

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
            if (sampler == null || maxDistance <= 0f || direction.sqrMagnitude < 1e-6f) return false;

            Vector3 dir = direction.normalized;
            int cx = Mathf.FloorToInt(origin.x);
            int cy = Mathf.FloorToInt(origin.z);

            bool hasX = Mathf.Abs(dir.x) > 1e-6f;
            bool hasZ = Mathf.Abs(dir.z) > 1e-6f;

            // 垂直射线快速精确解（0 步进误差，直接命中格内四角插值高度）
            if (!hasX && !hasZ)
            {
                if (!sampler(cx, cy, out byte code, out byte hByte)) return false;
                float fx = Mathf.Clamp01(origin.x - cx);
                float fz = Mathf.Clamp01(origin.z - cy);
                SampleCellCornerHeights(cx, cy, code, hByte, sampler, out float h00, out float h10, out float h01, out float h11);
                float groundY = EvalBilinear(h00, h10, h01, h11, fx, fz);

                if (origin.y <= groundY)
                {
                    hitCellX = cx;
                    hitCellY = cy;
                    hitPoint = new Vector3(origin.x, groundY, origin.z);
                    return true;
                }
                if (dir.y >= -1e-6f) return false;
                float tHit = (groundY - origin.y) / dir.y;
                if (tHit < 0f || tHit > maxDistance) return false;
                hitCellX = cx;
                hitCellY = cy;
                hitPoint = new Vector3(origin.x, groundY, origin.z);
                return true;
            }

            // 标准 2D Amanatides-Woo 格网 DDA 参数
            int stepX = hasX ? (dir.x > 0f ? 1 : -1) : 0;
            int stepZ = hasZ ? (dir.z > 0f ? 1 : -1) : 0;
            float tDeltaX = hasX ? Mathf.Abs(1f / dir.x) : float.PositiveInfinity;
            float tDeltaZ = hasZ ? Mathf.Abs(1f / dir.z) : float.PositiveInfinity;

            float nextGridX = stepX > 0 ? (cx + 1f) : cx;
            float nextGridZ = stepZ > 0 ? (cy + 1f) : cy;
            float tMaxX = hasX ? (nextGridX - origin.x) / dir.x : float.PositiveInfinity;
            float tMaxZ = hasZ ? (nextGridZ - origin.z) / dir.z : float.PositiveInfinity;
            if (tMaxX < 0f) tMaxX = 0f;
            if (tMaxZ < 0f) tMaxZ = 0f;

            float tEntry = 0f;
            int maxCellSteps = Mathf.CeilToInt(maxDistance * 2.5f) + 8;

            for (int iter = 0; iter < maxCellSteps && tEntry <= maxDistance; iter++)
            {
                float tExit = Mathf.Min(Mathf.Min(tMaxX, tMaxZ), maxDistance);
                if (tExit < tEntry) tExit = tEntry;

                if (sampler(cx, cy, out byte code, out byte hByte))
                {
                    SampleCellCornerHeights(cx, cy, code, hByte, sampler, out float h00, out float h10, out float h01, out float h11);

                    float d0 = SignedAboveGround(origin, dir, tEntry, cx, cy, h00, h10, h01, h11, out float g0);
                    if (d0 <= 0f)
                    {
                        Vector3 p0 = origin + dir * tEntry;
                        hitCellX = cx;
                        hitCellY = cy;
                        float yHit = Mathf.Clamp(p0.y, Mathf.Min(Mathf.Min(h00, h10), Mathf.Min(h01, h11)), g0);
                        hitPoint = new Vector3(p0.x, yHit, p0.z);
                        return true;
                    }

                    // 探测段中点与出口点（防对角脊线漏检），随后 7 次二分收敛至 < 1.1cm 精度
                    float tMid = 0.5f * (tEntry + tExit);
                    float dMid = SignedAboveGround(origin, dir, tMid, cx, cy, h00, h10, h01, h11, out _);
                    float d1 = SignedAboveGround(origin, dir, tExit, cx, cy, h00, h10, h01, h11, out _);

                    if (dMid <= 0f || d1 <= 0f)
                    {
                        float lo = dMid <= 0f ? tEntry : tMid;
                        float hi = dMid <= 0f ? tMid : tExit;
                        for (int b = 0; b < 7; b++)
                        {
                            float mid = 0.5f * (lo + hi);
                            float dm = SignedAboveGround(origin, dir, mid, cx, cy, h00, h10, h01, h11, out _);
                            if (dm <= 0f) hi = mid;
                            else lo = mid;
                        }
                        Vector3 pHit = origin + dir * hi;
                        float fx = Mathf.Clamp01(pHit.x - cx);
                        float fz = Mathf.Clamp01(pHit.z - cy);
                        float yExact = EvalBilinear(h00, h10, h01, h11, fx, fz);
                        hitCellX = cx;
                        hitCellY = cy;
                        hitPoint = new Vector3(pHit.x, yExact, pHit.z);
                        return true;
                    }
                }

                if (tExit >= maxDistance) break;

                if (tMaxX < tMaxZ)
                {
                    tEntry = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else if (tMaxZ < tMaxX)
                {
                    tEntry = tMaxZ;
                    tMaxZ += tDeltaZ;
                    cy += stepZ;
                }
                else
                {
                    tEntry = tMaxX;
                    tMaxX += tDeltaX;
                    tMaxZ += tDeltaZ;
                    cx += stepX;
                    cy += stepZ;
                }
            }

            return false;
        }

        private static bool IsHighObstacle(byte code) =>
            code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.CoverWall;

        private static void SampleCellCornerHeights(
            int cx,
            int cy,
            byte centerCode,
            byte centerHByte,
            CellSampler sampler,
            out float h00,
            out float h10,
            out float h01,
            out float h11)
        {
            float centerH = TerrainV6Height.DecodeCellHeight(centerCode, centerHByte);
            // 仅当格为坡道或邻格高度不同时求四角均值；普通同高区域快速零额外偏差
            h00 = EvalVertexHeight(cx, cy, centerCode, centerH, sampler);
            h10 = EvalVertexHeight(cx + 1, cy, centerCode, centerH, sampler);
            h01 = EvalVertexHeight(cx, cy + 1, centerCode, centerH, sampler);
            h11 = EvalVertexHeight(cx + 1, cy + 1, centerCode, centerH, sampler);
        }

        private static float EvalVertexHeight(int vx, int vy, byte fallbackCode, float fallbackH, CellSampler sampler)
        {
            float flatSum = 0f;
            float flatMax = -32f;
            float allSum = 0f;
            int flatCnt = 0;
            int cliffCnt = 0;
            int allCnt = 0;

            for (int dy = -1; dy <= 0; dy++)
            {
                for (int dx = -1; dx <= 0; dx++)
                {
                    byte c;
                    float ch;
                    if (sampler(vx + dx, vy + dy, out byte sc, out byte shb))
                    {
                        c = sc;
                        ch = TerrainV6Height.DecodeCellHeight(sc, shb);
                    }
                    else
                    {
                        c = fallbackCode;
                        ch = fallbackH;
                    }
                    allSum += ch;
                    allCnt++;
                    if (IsHighObstacle(c))
                    {
                        cliffCnt++;
                    }
                    else
                    {
                        flatSum += ch;
                        if (ch > flatMax) flatMax = ch;
                        flatCnt++;
                    }
                }
            }

            // 与 JobBuildTerrainMeshV6Continuous 的 KindCliffFoot 保持同源：崖脚交界锁定在平地高度 +0.02m
            if (cliffCnt > 0 && flatCnt > 0)
            {
                float flatRef = flatSum / flatCnt;
                return Mathf.Min(flatRef + 0.02f, flatMax + 0.03f);
            }
            return allCnt > 0 ? allSum / allCnt : fallbackH;
        }

        private static float EvalBilinear(float h00, float h10, float h01, float h11, float fx, float fz)
        {
            float a = Mathf.Lerp(h00, h10, fx);
            float b = Mathf.Lerp(h01, h11, fx);
            return Mathf.Lerp(a, b, fz);
        }

        private static float SignedAboveGround(
            Vector3 origin,
            Vector3 dir,
            float t,
            int cx,
            int cy,
            float h00,
            float h10,
            float h01,
            float h11,
            out float groundY)
        {
            Vector3 p = origin + dir * t;
            float fx = Mathf.Clamp01(p.x - cx);
            float fz = Mathf.Clamp01(p.z - cy);
            groundY = EvalBilinear(h00, h10, h01, h11, fx, fz);
            return p.y - groundY;
        }
    }
}
