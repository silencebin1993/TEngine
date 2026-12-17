using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// 局部无极化高程印章类型（为以后剧情要塞、手工精修斜坡与平滑样条河道预留连续地形接口）。
    /// </summary>
    public enum TerrainStampKind : byte
    {
        CircleFlatten = 0,
        CircleHill = 1,
        SplineRiver = 2,
        SplineRamp = 3,
    }

    /// <summary>
    /// 连续空间高程印章（纯 blittable 结构体，Burst 零分配）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TerrainStampV6
    {
        public TerrainStampKind Kind;
        public byte Reserved0;
        public ushort Reserved1;
        public float2 P0;
        public float2 P1;
        public float InnerRadius;
        public float OuterRadius;
        public float TargetHeight;
        public float Strength;

        /// <summary>计算世界坐标 (wx, wz) 在本印章影响后的连续高程。</summary>
        public float EvaluateHeight(float wx, float wz, float baseHeight)
        {
            float outer = math.max(OuterRadius, InnerRadius + 0.01f);
            float dist;
            float alongT = 0f;

            if (Kind == TerrainStampKind.SplineRiver || Kind == TerrainStampKind.SplineRamp)
            {
                float2 seg = P1 - P0;
                float lenSq = math.lengthsq(seg);
                alongT = lenSq > 1e-6f ? math.saturate(math.dot(new float2(wx, wz) - P0, seg) / lenSq) : 0f;
                float2 closest = P0 + seg * alongT;
                dist = math.distance(new float2(wx, wz), closest);
            }
            else
            {
                dist = math.distance(new float2(wx, wz), P0);
            }

            if (dist >= outer)
            {
                return baseHeight;
            }

            float u = math.saturate((dist - InnerRadius) / (outer - InnerRadius));
            float w = (1f - u * u * (3f - 2f * u)) * math.saturate(Strength);
            if (w <= 0f)
            {
                return baseHeight;
            }

            if (Kind == TerrainStampKind.SplineRamp)
            {
                // P0.y 由 TargetHeight 降/升到 P1，此处利用 TargetHeight 作为终点高程、baseHeight 平滑对接
                float rampH = math.lerp(baseHeight, TargetHeight, alongT);
                return math.lerp(baseHeight, rampH, w);
            }

            if (Kind == TerrainStampKind.CircleHill)
            {
                return baseHeight + TargetHeight * w;
            }

            return math.lerp(baseHeight, TargetHeight, w);
        }
    }

    /// <summary>
    /// 按星球 ID 管理的运行时高程印章注册表（无印章时 0 遍历 0 分配）。
    /// </summary>
    public static class TerrainV6StampRegistry
    {
        private static readonly object LockObj = new object();
        private static readonly Dictionary<string, List<TerrainStampV6>> ByPlanet =
            new Dictionary<string, List<TerrainStampV6>>(StringComparer.Ordinal);

        public static void Register(string planetId, in TerrainStampV6 stamp)
        {
            string key = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            lock (LockObj)
            {
                if (!ByPlanet.TryGetValue(key, out List<TerrainStampV6> list))
                {
                    list = new List<TerrainStampV6>(8);
                    ByPlanet[key] = list;
                }
                list.Add(stamp);
            }
        }

        public static void Clear(string planetId = null)
        {
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(planetId))
                {
                    ByPlanet.Clear();
                }
                else
                {
                    ByPlanet.Remove(planetId);
                }
            }
        }

        public static int CopyOverlapping(
            string planetId,
            float chunkMinX,
            float chunkMinZ,
            float chunkMaxX,
            float chunkMaxZ,
            NativeList<TerrainStampV6> outList)
        {
            if (!outList.IsCreated) return 0;
            outList.Clear();
            string key = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            lock (LockObj)
            {
                if (!ByPlanet.TryGetValue(key, out List<TerrainStampV6> list) || list.Count == 0)
                {
                    return 0;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    TerrainStampV6 s = list[i];
                    float pad = math.max(s.OuterRadius, s.InnerRadius) + 1f;
                    float minX = math.min(s.P0.x, (s.Kind == TerrainStampKind.SplineRiver || s.Kind == TerrainStampKind.SplineRamp) ? s.P1.x : s.P0.x) - pad;
                    float maxX = math.max(s.P0.x, (s.Kind == TerrainStampKind.SplineRiver || s.Kind == TerrainStampKind.SplineRamp) ? s.P1.x : s.P0.x) + pad;
                    float minZ = math.min(s.P0.y, (s.Kind == TerrainStampKind.SplineRiver || s.Kind == TerrainStampKind.SplineRamp) ? s.P1.y : s.P0.y) - pad;
                    float maxZ = math.max(s.P0.y, (s.Kind == TerrainStampKind.SplineRiver || s.Kind == TerrainStampKind.SplineRamp) ? s.P1.y : s.P0.y) + pad;
                    if (maxX < chunkMinX || minX > chunkMaxX || maxZ < chunkMinZ || minZ > chunkMaxZ)
                    {
                        continue;
                    }
                    outList.Add(s);
                }
                return outList.Length;
            }
        }
    }
}
