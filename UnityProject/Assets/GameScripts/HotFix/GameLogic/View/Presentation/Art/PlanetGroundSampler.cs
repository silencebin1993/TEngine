using System;
using BinGames.Sim;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 只读草地地形高度与坡面射线采样契约（零改 WorldPlanetView.cs）：
    /// 仅当 GenV6 地形激活且地点为家园星球表面（HomeValleyLayout.RegionId）时返回真实高度；
    /// 其余地点或非 GenV6 模式恒返回 0f，确保与旧平地/室内零偏移。
    /// WorldPlanetView.SampleGroundY 已包含 OriginOffset.y（-0.04m），调用方只需在原平地 baseY 上叠加一次 SampleY。
    /// </summary>
    public static class PlanetGroundSampler
    {
        public static bool IsActiveForObserved()
        {
            return IsActiveForSite(WorldView.ObservedSiteId);
        }

        public static bool IsActiveForSite(string siteId)
        {
            return WorldPlanetView.GenV6Active
                   && string.Equals(siteId, HomeValleyLayout.RegionId, StringComparison.Ordinal);
        }

        public static float SampleY(float worldX, float worldZ, bool planetSurface = true)
        {
            if (!planetSurface || !WorldPlanetView.GenV6Active)
            {
                return 0f;
            }
            return WorldPlanetView.SampleGroundY(worldX, worldZ);
        }

        /// <summary>
        /// 画面射线与星球地形表面求交（返回世界模拟坐标）：
        /// GenV6 激活时经 3 次固定点迭代收敛到真实地形高度；非 GenV6 时直接与 y=0 平面求交。
        /// </summary>
        public static bool TryRayToPlanetGround(Ray ray, out Vector3 worldPoint)
        {
            Ray worldRay = ViewOrigin.ToWorld(ray);
            if (Mathf.Abs(worldRay.direction.y) < 1e-4f)
            {
                worldPoint = default;
                return false;
            }

            if (!WorldPlanetView.GenV6Active)
            {
                float t0 = -worldRay.origin.y / worldRay.direction.y;
                if (t0 <= 0f)
                {
                    worldPoint = default;
                    return false;
                }
                Vector3 flat = worldRay.origin + worldRay.direction * t0;
                flat.y = 0f;
                worldPoint = flat;
                return true;
            }

            float planeY = 0f;
            Vector3 pt = default;
            for (int iter = 0; iter < 3; iter++)
            {
                float t = (planeY - worldRay.origin.y) / worldRay.direction.y;
                if (t <= 0f)
                {
                    worldPoint = default;
                    return false;
                }
                pt = worldRay.origin + worldRay.direction * t;
                planeY = WorldPlanetView.SampleGroundY(pt.x, pt.z);
            }

            pt.y = planeY;
            worldPoint = pt;
            return true;
        }
    }
}
