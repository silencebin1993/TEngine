using System;
using BinGames.Sim;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 统一地形高度、坡面法线、占地高差与连续射线拾取契约（消费 WorldPlanetView 契约 B）。
    /// 仅当 GenV6 地形激活且地点为家园星球表面（HomeValleyLayout.RegionId）时返回真实高度/法线/射线交点；
    /// 其余地点（室内/旧平面模式）恒返回 0f / Vector3.up / y=0 平面求交，保证零回归。
    /// WorldPlanetView.SampleGroundY 与 TrySampleGround 已包含 OriginOffset.y 及水平相位补偿。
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

        /// <summary>当前观察站点是否处于无缝真 3D 球面星球模式（切回室内/远征/平地时为 false，零影响）。</summary>
        public static bool IsRealSphereActive =>
            WorldPlanetView.IsRealSphereActive && IsActiveForObserved();

        /// <summary>
        /// 将逻辑 2D 地表坐标 (wx, wz) 与离地高度偏置 heightOffset 投影至真 3D 球面表现坐标（已包含 ViewOrigin 偏移）及球面法线对齐旋转。
        /// 非真球模式下返回 false，并输出平面视图坐标 + Quaternion.identity。
        /// </summary>
        public static bool TryProjectToPlanetSurface(
            float wx,
            float heightOffset,
            float wz,
            out Vector3 worldPos,
            out Quaternion surfaceUpRot)
        {
            if (IsRealSphereActive
                && WorldPlanetView.TryProjectToSphereSurface(wx, heightOffset, wz, out worldPos, out surfaceUpRot))
            {
                return true;
            }

            float y = SampleY(wx, wz, planetSurface: IsActiveForObserved()) + heightOffset;
            worldPos = BinGames.Sim.ViewOrigin.ToView(new Vector3(wx, y, wz));
            surfaceUpRot = Quaternion.identity;
            return false;
        }

        public static float SampleY(float worldX, float worldZ, bool planetSurface = true)
        {
            if (!planetSurface || !WorldPlanetView.GenV6Active)
            {
                return 0f;
            }
            return WorldPlanetView.SampleGroundY(worldX, worldZ);
        }

        public static bool SampleHeightAndNormal(float worldX, float worldZ, out float groundY, out Vector3 normal, bool planetSurface = true)
        {
            if (planetSurface && WorldPlanetView.GenV6Active
                && WorldPlanetView.TrySampleGround(worldX, worldZ, out groundY, out normal))
            {
                if (normal.sqrMagnitude < 1e-6f)
                {
                    normal = Vector3.up;
                }
                return true;
            }

            groundY = 0f;
            normal = Vector3.up;
            return false;
        }

        /// <summary>
        /// 采样多格建筑占地（中心 + 四角 + 四边中点）的地面高程与最大坡度比，供预览框、地基裙边与坡度校验共用。
        /// </summary>
        public static void SampleFootprintRange(
            Vector2 center,
            int footprintW,
            int footprintH,
            int rotationDeg,
            out float minY,
            out float maxY,
            out float centerY,
            out float maxSlopeGrade)
        {
            Vector2Int rot = GridMath.RotatedSize(Mathf.Max(1, footprintW), Mathf.Max(1, footprintH), rotationDeg);
            float hx = rot.x * 0.5f;
            float hz = rot.y * 0.5f;
            centerY = SampleY(center.x, center.y, true);
            minY = centerY;
            maxY = centerY;

            if (!WorldPlanetView.GenV6Active)
            {
                maxSlopeGrade = 0f;
                return;
            }

            float y00 = SampleY(center.x - hx, center.y - hz, true);
            float y10 = SampleY(center.x + hx, center.y - hz, true);
            float y01 = SampleY(center.x - hx, center.y + hz, true);
            float y11 = SampleY(center.x + hx, center.y + hz, true);
            float yN = SampleY(center.x, center.y + hz, true);
            float yS = SampleY(center.x, center.y - hz, true);
            float yE = SampleY(center.x + hx, center.y, true);
            float yW = SampleY(center.x - hx, center.y, true);

            minY = Mathf.Min(minY, Mathf.Min(Mathf.Min(y00, y10), Mathf.Min(y01, y11)));
            minY = Mathf.Min(minY, Mathf.Min(Mathf.Min(yN, yS), Mathf.Min(yE, yW)));
            maxY = Mathf.Max(maxY, Mathf.Max(Mathf.Max(y00, y10), Mathf.Max(y01, y11)));
            maxY = Mathf.Max(maxY, Mathf.Max(Mathf.Max(yN, yS), Mathf.Max(yE, yW)));

            float diag = Mathf.Max(1f, Mathf.Sqrt(rot.x * rot.x + rot.y * rot.y));
            float gx = Mathf.Abs(yE - yW) / Mathf.Max(1f, rot.x);
            float gz = Mathf.Abs(yN - yS) / Mathf.Max(1f, rot.y);
            float gd1 = Mathf.Abs(y11 - y00) / diag;
            float gd2 = Mathf.Abs(y10 - y01) / diag;
            maxSlopeGrade = Mathf.Max(Mathf.Max(gx, gz), Mathf.Max(gd1, gd2));
        }

        /// <summary>
        /// 画面（视图空间）射线与星球地形表面求交（返回世界模拟坐标）：
        /// 先通过 ViewOrigin.ToWorld 转到世界空间，再交由 WorldPlanetView.TryRaycastGround 处理。
        /// </summary>
        public static bool TryRayToPlanetGround(Ray viewRay, out Vector3 worldPoint, float maxDistance = 2000f)
        {
            return TryWorldRayToPlanetGround(ViewOrigin.ToWorld(viewRay), out worldPoint, maxDistance);
        }

        /// <summary>
        /// 世界空间射线与地形表面求交（返回世界模拟坐标）：
        /// GenV6 激活时优先走 WorldPlanetView.TryRaycastGround（契约 B：要求世界空间射线，TerrainV6Raycast.RaycastContinuous + OriginOffset 补偿）；
        /// 非 GenV6 时走 y=0 平面求交，GenV6 未命中时走 4 次固定点迭代兜底。
        /// </summary>
        public static bool TryWorldRayToPlanetGround(Ray worldRay, out Vector3 worldPoint, float maxDistance = 2000f)
        {
            bool genActive = WorldPlanetView.GenV6Active && IsActiveForObserved();
            if (genActive && WorldPlanetView.TryRaycastGround(worldRay, out worldPoint, maxDistance))
            {
                return true;
            }

            if (Mathf.Abs(worldRay.direction.y) < 1e-4f)
            {
                worldPoint = default;
                return false;
            }

            if (!genActive)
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

            // 兜底固定点迭代（当射线略越过主视野块边界或 TryRaycastGround 未返回交点时）
            float planeY = 0f;
            Vector3 pt = default;
            for (int iter = 0; iter < 4; iter++)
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

        /// <summary>屏幕像素坐标拾取地面世界坐标。</summary>
        public static bool TryScreenToPlanetGround(Camera camera, Vector3 screenPos, out Vector3 worldPoint, float maxDistance = 2000f)
        {
            if (camera == null)
            {
                worldPoint = default;
                return false;
            }
            return TryRayToPlanetGround(camera.ScreenPointToRay(screenPos), out worldPoint, maxDistance);
        }

        /// <summary>屏幕像素坐标直接拾取地形网格格心。</summary>
        public static bool TryRayToPlanetCell(Camera camera, Vector3 screenPos, out GridCell cell)
        {
            if (!TryScreenToPlanetGround(camera, screenPos, out Vector3 hit))
            {
                cell = default;
                return false;
            }
            cell = GridCell.FromWorld(new Vector2(hit.x, hit.z));
            return true;
        }

        /// <summary>供 VehicleGroundModule 调用的扁平高度采样委托（避免在 Main 层引用 HotFix）。</summary>
        public static float SampleYForVehicle(float worldX, float worldZ)
        {
            return WorldPlanetView.GenV6Active ? WorldPlanetView.SampleGroundY(worldX, worldZ) : 0f;
        }

        /// <summary>
        /// 把独立逻辑偏航角（Yaw 度，前向=+Z）平滑贴合到给定坡面法线。
        /// 契约 F：严禁把 transform.eulerAngles.y 回传给本方法（斜坡 ZXY 欧拉反解会自漂移打转）；必须传入独立逻辑偏航标量。
        /// </summary>
        public static Quaternion AlignYawToNormal(float yawDeg, Vector3 normal, float maxTiltDeg = 22f)
        {
            Quaternion yawRot = Quaternion.Euler(0f, yawDeg, 0f);
            if (normal.sqrMagnitude < 1e-6f)
            {
                return yawRot;
            }
            Vector3 n = normal.normalized;
            if (n.y < 0f)
            {
                n = -n;
            }
            float angle = Vector3.Angle(Vector3.up, n);
            if (angle <= 0.05f)
            {
                return yawRot;
            }
            if (angle > maxTiltDeg)
            {
                n = Vector3.Slerp(Vector3.up, n, maxTiltDeg / angle).normalized;
            }
            return Quaternion.FromToRotation(Vector3.up, n) * yawRot;
        }

        /// <summary>
        /// 契约 F：从既有四元数中以几何去倾方式提取偏航角并重新贴坡（零欧拉反解漂移；推荐业务层仍优先传独立逻辑 yawDeg）。
        /// </summary>
        public static Quaternion AlignYawToNormalFromCurrent(Quaternion currentRot, Vector3 normal, float maxTiltDeg = 22f)
        {
            Vector3 curUp = currentRot * Vector3.up;
            Quaternion leveled = Quaternion.FromToRotation(curUp, Vector3.up) * currentRot;
            Vector3 fwd = leveled * Vector3.forward;
            float yawDeg = (fwd.x * fwd.x + fwd.z * fwd.z) > 1e-6f ? Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg : 0f;
            return AlignYawToNormal(yawDeg, normal, maxTiltDeg);
        }
    }
}
