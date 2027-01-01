using System;
using System.Collections.Generic;
using GameLogic.Campaign.Combat;
using Unity.Mathematics;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 3D 悬崖/巨石/建筑装饰资产的精确连续碰撞圆定义（x=世界X, y=世界Z, z=半径米，零 MeshCollider）。
    /// </summary>
    [Serializable]
    public struct TerrainPropColliderCircle
    {
        public float WorldX;
        public float WorldZ;
        public float Radius;

        public TerrainPropColliderCircle(float worldX, float worldZ, float radius)
        {
            WorldX = worldX;
            WorldZ = worldZ;
            Radius = radius;
        }

        public float3 ToObstacleFloat3() => new float3(WorldX, WorldZ, Radius);
    }

    /// <summary>
    /// GenV6 连续障碍圆桥接接口：
    /// 供未来正式 3D 岩石/悬崖资产或手工剧情地标将精细碰撞圆经桥接层 <see cref="CombatSite.SetTerrainCircles"/> 合成注入，
    /// 由底层 <see cref="BinGames.Sim.Combat.CombatLogic.MoveCollide"/> 执行零穿模圆弧滑移。
    /// </summary>
    public static class TerrainV6ObstacleBridge
    {
        public const int DefaultMaxMergedObstacles = 1536;
        public const int CombatTerrainCircleLimit = 2048;

        private static readonly List<float2> ActiveUnitPosScratch = new List<float2>(128);
        private static readonly HashSet<long> ActiveChunkSet = new HashSet<long>();
        private static readonly List<long> ActiveChunkSorted = new List<long>(64);
        private static readonly HashSet<long> SeenCircleKeySet = new HashSet<long>();
        private static readonly List<float3> ActiveMergedScratch = new List<float3>(CombatTerrainCircleLimit);
        private static CombatSite _lastSyncedSite;
        private static TerrainV6GridSource _lastSyncedSource;
        private static long _lastActiveChunkSig;
        private static int _lastLandmarkRev = int.MinValue;
        private static int _lastEcoVer = int.MinValue;
        private static bool _hasActiveSync;

        public static void ResetActiveUnitSyncCache()
        {
            _lastSyncedSite = null;
            _lastSyncedSource = null;
            _lastActiveChunkSig = 0L;
            _lastLandmarkRev = int.MinValue;
            _lastEcoVer = int.MinValue;
            _hasActiveSync = false;
            ActiveUnitPosScratch.Clear();
            ActiveChunkSet.Clear();
            ActiveChunkSorted.Clear();
            SeenCircleKeySet.Clear();
            ActiveMergedScratch.Clear();
        }

        /// <summary>
        /// 围绕活跃地面单位 3×3 Chunk 收集确定性障碍圆并注入 <see cref="CombatSite.SetTerrainCircles"/>（完全解耦相机视锥/缩放/LOD）：
        /// 仅在活跃 Chunk 集合或模板/生态参数变化时重建，稳态零拷贝、零每帧全图扫描。
        /// </summary>
        public static bool SyncActiveUnitObstacles(
            CombatSite site,
            TerrainV6GridSource source,
            int maxCount = CombatTerrainCircleLimit)
        {
            if (site == null || site.IsDisposed || source == null) return false;
            site.CollectActiveGroundUnitPositions(ActiveUnitPosScratch);
            return SyncActiveUnitObstacles(site, source, ActiveUnitPosScratch, maxCount);
        }

        /// <summary>显式传入活跃地面单位位置列表的版本（供测试及定制调用）。</summary>
        public static bool SyncActiveUnitObstacles(
            CombatSite site,
            TerrainV6GridSource source,
            IReadOnlyList<float2> activeUnitPositions,
            int maxCount = CombatTerrainCircleLimit)
        {
            if (site == null || site.IsDisposed || source == null) return false;
            int cap = maxCount > 0 ? Math.Min(maxCount, CombatTerrainCircleLimit) : CombatTerrainCircleLimit;

            ActiveChunkSet.Clear();
            int chunkSize = BinGames.Sim.TerrainGenV6.TerrainV6Const.ChunkSize;
            int unitCount = activeUnitPositions != null ? activeUnitPositions.Count : 0;
            for (int i = 0; i < unitCount; i++)
            {
                float2 p = activeUnitPositions[i];
                int cx = BinGames.Sim.TerrainGenV6.TerrainV6Math.FloorDiv((int)math.floor(p.x), chunkSize);
                int cy = BinGames.Sim.TerrainGenV6.TerrainV6Math.FloorDiv((int)math.floor(p.y), chunkSize);
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ncy = cy + dy;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int ncx = cx + dx;
                        if (source.ChunkExists(ncx, ncy, chunkSize))
                        {
                            ActiveChunkSet.Add(BinGames.Sim.TerrainGenV6.TerrainV6Math.PackChunkKey(ncx, ncy));
                        }
                    }
                }
            }

            ActiveChunkSorted.Clear();
            foreach (long k in ActiveChunkSet) ActiveChunkSorted.Add(k);
            ActiveChunkSorted.Sort();

            ulong uh = 14695981039346656037UL;
            uh = unchecked((uh ^ (ulong)ActiveChunkSorted.Count) * 1099511628211UL);
            for (int i = 0; i < ActiveChunkSorted.Count; i++)
            {
                uh = unchecked((uh ^ (ulong)ActiveChunkSorted[i]) * 1099511628211UL);
            }
            long sig = unchecked((long)uh);
            int lmRev = source.LandmarkTemplateRevision;
            int ecoVer = BinGames.Sim.TerrainEcologyKit.TerrainEcologySharedParams.Version;

            if (_hasActiveSync &&
                ReferenceEquals(site, _lastSyncedSite) &&
                ReferenceEquals(source, _lastSyncedSource) &&
                sig == _lastActiveChunkSig &&
                lmRev == _lastLandmarkRev &&
                ecoVer == _lastEcoVer)
            {
                return false;
            }

            _hasActiveSync = true;
            _lastSyncedSite = site;
            _lastSyncedSource = source;
            _lastActiveChunkSig = sig;
            _lastLandmarkRev = lmRev;
            _lastEcoVer = ecoVer;

            ActiveMergedScratch.Clear();
            SeenCircleKeySet.Clear();

            for (int i = 0; i < ActiveChunkSorted.Count && ActiveMergedScratch.Count < cap; i++)
            {
                long key = ActiveChunkSorted[i];
                int cx = (int)(key >> 32);
                int cy = (int)key;
                if (!source.TryGetChunkObstacles(cx, cy, out _, out float3[] circles) || circles == null)
                {
                    continue;
                }
                for (int c = 0; c < circles.Length && ActiveMergedScratch.Count < cap; c++)
                {
                    float3 cir = circles[c];
                    if (cir.z <= 0.01f) continue;
                    // 跨 Chunk 边界圆按 0.25m 量化键去重
                    int qx = (int)math.round(cir.x * 4f);
                    int qz = (int)math.round(cir.y * 4f);
                    long dkey = ((long)qx << 32) ^ (uint)qz;
                    if (!SeenCircleKeySet.Add(dkey)) continue;
                    ActiveMergedScratch.Add(cir);
                }
            }

            site.SetTerrainCircles(ActiveMergedScratch);
            return true;
        }

        public static void MergeTerrainObstacles(
            IReadOnlyList<float3> baseObstacles,
            IReadOnlyList<float3> propObstacles,
            List<float3> outMerged,
            int maxCount = DefaultMaxMergedObstacles)
        {
            if (outMerged == null) return;
            outMerged.Clear();
            int cap = maxCount > 0 ? maxCount : DefaultMaxMergedObstacles;

            if (baseObstacles != null)
            {
                for (int i = 0; i < baseObstacles.Count && outMerged.Count < cap; i++)
                {
                    if (baseObstacles[i].z > 0.01f)
                    {
                        outMerged.Add(baseObstacles[i]);
                    }
                }
            }

            if (propObstacles != null)
            {
                for (int i = 0; i < propObstacles.Count && outMerged.Count < cap; i++)
                {
                    if (propObstacles[i].z > 0.01f)
                    {
                        outMerged.Add(propObstacles[i]);
                    }
                }
            }
        }

        public static void MergeTerrainObstacles(
            IReadOnlyList<float3> baseObstacles,
            IReadOnlyList<TerrainPropColliderCircle> propCircles,
            List<float3> outMerged,
            int maxCount = DefaultMaxMergedObstacles)
        {
            MergeTerrainObstacles(baseObstacles, propCircles, null, outMerged, maxCount);
        }

        /// <summary>
        /// 合并基础地形障碍、地标/桥墩圆与生态道具（树干/死木/断层/山岩/套件）实体碰撞圆（零 GC）。
        /// </summary>
        public static void MergeTerrainObstacles(
            IReadOnlyList<float3> baseObstacles,
            IReadOnlyList<TerrainPropColliderCircle> propCircles,
            IReadOnlyList<TerrainPropColliderCircle> ecoPropCircles,
            List<float3> outMerged,
            int maxCount = DefaultMaxMergedObstacles)
        {
            if (outMerged == null) return;
            outMerged.Clear();
            int cap = maxCount > 0 ? maxCount : DefaultMaxMergedObstacles;

            if (baseObstacles != null)
            {
                for (int i = 0; i < baseObstacles.Count && outMerged.Count < cap; i++)
                {
                    if (baseObstacles[i].z > 0.01f)
                    {
                        outMerged.Add(baseObstacles[i]);
                    }
                }
            }

            if (propCircles != null)
            {
                for (int i = 0; i < propCircles.Count && outMerged.Count < cap; i++)
                {
                    if (propCircles[i].Radius > 0.01f)
                    {
                        outMerged.Add(propCircles[i].ToObstacleFloat3());
                    }
                }
            }

            if (ecoPropCircles != null)
            {
                for (int i = 0; i < ecoPropCircles.Count && outMerged.Count < cap; i++)
                {
                    if (ecoPropCircles[i].Radius > 0.01f)
                    {
                        outMerged.Add(ecoPropCircles[i].ToObstacleFloat3());
                    }
                }
            }
        }

        /// <summary>
        /// 按焦点半径空间裁剪并合并地标圆与生态实体圆（优先保留距焦点更近的建筑/地标与实体树岩，零 GC）。
        /// </summary>
        public static void MergeTerrainObstaclesNear(
            float focusX,
            float focusZ,
            float maxRadiusMeters,
            IReadOnlyList<TerrainPropColliderCircle> landmarkCircles,
            IReadOnlyList<TerrainPropColliderCircle> ecoPropCircles,
            List<float3> outMerged,
            int maxCount = DefaultMaxMergedObstacles)
        {
            if (outMerged == null) return;
            outMerged.Clear();
            int cap = maxCount > 0 ? maxCount : DefaultMaxMergedObstacles;
            bool useRadius = maxRadiusMeters > 1f;
            float r2 = maxRadiusMeters * maxRadiusMeters;

            if (landmarkCircles != null)
            {
                for (int i = 0; i < landmarkCircles.Count && outMerged.Count < cap; i++)
                {
                    TerrainPropColliderCircle c = landmarkCircles[i];
                    if (c.Radius <= 0.01f) continue;
                    if (useRadius)
                    {
                        float dx = c.WorldX - focusX;
                        float dz = c.WorldZ - focusZ;
                        float allow = maxRadiusMeters + c.Radius;
                        if (dx * dx + dz * dz > allow * allow) continue;
                    }
                    outMerged.Add(c.ToObstacleFloat3());
                }
            }

            if (ecoPropCircles != null)
            {
                for (int i = 0; i < ecoPropCircles.Count && outMerged.Count < cap; i++)
                {
                    TerrainPropColliderCircle c = ecoPropCircles[i];
                    if (c.Radius <= 0.01f) continue;
                    if (useRadius)
                    {
                        float dx = c.WorldX - focusX;
                        float dz = c.WorldZ - focusZ;
                        float maxD2 = r2 + c.Radius * c.Radius + 2f * maxRadiusMeters * c.Radius;
                        if (dx * dx + dz * dz > maxD2) continue;
                    }
                    outMerged.Add(c.ToObstacleFloat3());
                }
            }
        }

        public static void ApplyToCombatSite(
            CombatSite site,
            IReadOnlyList<float3> baseObstacles,
            IReadOnlyList<float3> propObstacles,
            int maxCount = DefaultMaxMergedObstacles)
        {
            if (site == null) return;
            var merged = new List<float3>((baseObstacles?.Count ?? 0) + (propObstacles?.Count ?? 0));
            MergeTerrainObstacles(baseObstacles, propObstacles, merged, maxCount);
            site.SetTerrainCircles(merged);
        }
    }
}
