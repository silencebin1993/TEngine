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
        public const int DefaultMaxMergedObstacles = 512;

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
