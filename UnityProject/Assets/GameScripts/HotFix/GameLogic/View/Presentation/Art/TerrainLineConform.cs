using System.Collections.Generic;
using BinGames.Sim;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 零 GC 贴坡线/圈/框细分工具：
    /// 沿每段 XZ 坐标按 1.0~1.5m 步长（陡坡自动加密至 0.65m）采样真实地形高度与坡面法线，
    /// 并沿法线方向微小抬升 0.06~0.12m 写入 LineRenderer（世界空间 ViewOrigin.ToView），彻底消除穿坡与 Z-fighting。
    /// </summary>
    public static class TerrainLineConform
    {
        public const float DefaultStepMeters = 1.25f;
        public const float DefaultNormalLift = 0.08f;
        private const int MaxOutputPoints = 512;

        private static readonly List<Vector3> ScratchViewPts = new List<Vector3>(256);

        /// <summary>返回单点贴地抬升后的视图坐标（供终点标记/红叉等使用）。</summary>
        public static Vector3 LiftPointToView(float worldX, float worldZ, float liftAlongNormal = DefaultNormalLift)
        {
            if (PlanetGroundSampler.IsRealSphereActive
                && PlanetGroundSampler.TryProjectToPlanetSurface(worldX, liftAlongNormal, worldZ, out Vector3 sphereView, out _))
            {
                return sphereView;
            }
            PlanetGroundSampler.SampleHeightAndNormal(worldX, worldZ, out float gy, out Vector3 normal);
            Vector3 world = new Vector3(worldX, gy, worldZ) + normal * liftAlongNormal;
            return ViewOrigin.ToView(world);
        }

        /// <summary>写入两点间贴坡线段。</summary>
        public static void SetSegment(
            LineRenderer lr,
            Vector2 a,
            Vector2 b,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            ScratchViewPts.Clear();
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            lr.loop = false;
            AppendSegment(a, b, liftAlongNormal, stepMeters, conform, includeStart: true);
            Flush(lr);
        }

        /// <summary>写入多点折线（可选闭合），段间自动沿坡细分并沿法线微抬。</summary>
        public static void SetPolyline(
            LineRenderer lr,
            IReadOnlyList<Vector2> worldPts,
            bool closed = false,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            if (worldPts == null || worldPts.Count == 0)
            {
                lr.positionCount = 0;
                return;
            }
            if (worldPts.Count == 1)
            {
                lr.loop = false;
                lr.positionCount = 1;
                lr.SetPosition(0, LiftPointToView(worldPts[0].x, worldPts[0].y, liftAlongNormal));
                return;
            }

            ScratchViewPts.Clear();
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            lr.loop = closed;
            int count = worldPts.Count;
            for (int i = 0; i < count - 1; i++)
            {
                AppendSegment(worldPts[i], worldPts[i + 1], liftAlongNormal, stepMeters, conform, includeStart: i == 0);
                if (ScratchViewPts.Count >= MaxOutputPoints) break;
            }
            if (closed && ScratchViewPts.Count < MaxOutputPoints)
            {
                AppendSegment(worldPts[count - 1], worldPts[0], liftAlongNormal, stepMeters, conform, includeStart: false, includeEnd: false);
            }
            Flush(lr);
        }

        /// <summary>写入 double2 列表折线（供 CombatSite.CopyRoute 零分配直接喂入）。</summary>
        public static void SetPolyline(
            LineRenderer lr,
            Vector2 start,
            IReadOnlyList<Unity.Mathematics.double2> routePts,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            ScratchViewPts.Clear();
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            lr.loop = false;
            Vector2 prev = start;
            if (routePts == null || routePts.Count == 0)
            {
                ScratchViewPts.Add(LiftPointToView(start.x, start.y, liftAlongNormal));
                Flush(lr);
                return;
            }
            for (int i = 0; i < routePts.Count && ScratchViewPts.Count < MaxOutputPoints; i++)
            {
                Vector2 next = new Vector2((float)routePts[i].x, (float)routePts[i].y);
                AppendSegment(prev, next, liftAlongNormal, stepMeters, conform, includeStart: i == 0);
                prev = next;
            }
            Flush(lr);
        }

        /// <summary>写入 int2 格子路径折线（供攻城流场等直接喂入）。</summary>
        public static void SetPolyline(
            LineRenderer lr,
            IReadOnlyList<Unity.Mathematics.int2> cellPts,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            if (cellPts == null || cellPts.Count < 2)
            {
                lr.positionCount = 0;
                return;
            }
            ScratchViewPts.Clear();
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            lr.loop = false;
            Vector2 prev = new Vector2(cellPts[0].x, cellPts[0].y);
            for (int i = 1; i < cellPts.Count && ScratchViewPts.Count < MaxOutputPoints; i++)
            {
                Vector2 next = new Vector2(cellPts[i].x, cellPts[i].y);
                AppendSegment(prev, next, liftAlongNormal, stepMeters, conform, includeStart: i == 1);
                prev = next;
            }
            Flush(lr);
        }

        /// <summary>写入 GridCell 路径折线（供拖墙敌方来路预览线等）。</summary>
        public static void SetPolyline(
            LineRenderer lr,
            IReadOnlyList<GameLogic.Campaign.Grid.GridCell> cellPts,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            if (cellPts == null || cellPts.Count < 2)
            {
                lr.positionCount = 0;
                return;
            }
            ScratchViewPts.Clear();
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            lr.loop = false;
            Vector2 prev = new Vector2(cellPts[0].X, cellPts[0].Y);
            for (int i = 1; i < cellPts.Count && ScratchViewPts.Count < MaxOutputPoints; i++)
            {
                Vector2 next = new Vector2(cellPts[i].X, cellPts[i].Y);
                AppendSegment(prev, next, liftAlongNormal, stepMeters, conform, includeStart: i == 1);
                prev = next;
            }
            Flush(lr);
        }

        /// <summary>写入矩形框（四边沿坡细分）。</summary>
        public static void SetRectBox(
            LineRenderer lr,
            float x0,
            float z0,
            float x1,
            float z1,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            ScratchViewPts.Clear();
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            lr.loop = true;
            Vector2 p0 = new Vector2(x0, z0);
            Vector2 p1 = new Vector2(x1, z0);
            Vector2 p2 = new Vector2(x1, z1);
            Vector2 p3 = new Vector2(x0, z1);
            AppendSegment(p0, p1, liftAlongNormal, stepMeters, conform, includeStart: true);
            AppendSegment(p1, p2, liftAlongNormal, stepMeters, conform, includeStart: false);
            AppendSegment(p2, p3, liftAlongNormal, stepMeters, conform, includeStart: false);
            AppendSegment(p3, p0, liftAlongNormal, stepMeters, conform, includeStart: false, includeEnd: false);
            Flush(lr);
        }

        /// <summary>写入贴坡圆环（弧长步长自适应细分，防止大半径圈跨坡穿模）。</summary>
        public static void SetCircle(
            LineRenderer lr,
            Vector2 center,
            float radius,
            int minSegments = 36,
            float liftAlongNormal = DefaultNormalLift,
            float stepMeters = DefaultStepMeters)
        {
            if (lr == null) return;
            float safeR = Mathf.Max(0.1f, radius);
            bool conform = PlanetGroundSampler.IsActiveForObserved();
            int segs = Mathf.Max(12, minSegments);
            if (conform)
            {
                float arcStep = Mathf.Clamp(stepMeters, 0.75f, 2.0f);
                segs = Mathf.Clamp(Mathf.CeilToInt((2f * Mathf.PI * safeR) / arcStep), minSegments, MaxOutputPoints);
            }
            else
            {
                segs = Mathf.Clamp(minSegments, 12, MaxOutputPoints);
            }

            ScratchViewPts.Clear();
            lr.loop = true;
            float inv = (Mathf.PI * 2f) / segs;
            for (int i = 0; i < segs; i++)
            {
                float a = i * inv;
                float wx = center.x + Mathf.Cos(a) * safeR;
                float wz = center.y + Mathf.Sin(a) * safeR;
                ScratchViewPts.Add(LiftPointToView(wx, wz, liftAlongNormal));
            }
            Flush(lr);
        }

        private static void AppendSegment(
            Vector2 a,
            Vector2 b,
            float liftAlongNormal,
            float stepMeters,
            bool conform,
            bool includeStart,
            bool includeEnd = true)
        {
            if (includeStart && ScratchViewPts.Count < MaxOutputPoints)
            {
                ScratchViewPts.Add(LiftPointToView(a.x, a.y, liftAlongNormal));
            }

            float dist = Vector2.Distance(a, b);
            if (!conform || dist <= 0.05f)
            {
                if (includeEnd && ScratchViewPts.Count < MaxOutputPoints)
                {
                    ScratchViewPts.Add(LiftPointToView(b.x, b.y, liftAlongNormal));
                }
                return;
            }

            // 陡坡自动加密：检查中点坡度，明显倾斜时步长减半至约 0.7m
            float safeStep = Mathf.Clamp(stepMeters, 0.5f, 3.0f);
            float midX = (a.x + b.x) * 0.5f;
            float midZ = (a.y + b.y) * 0.5f;
            PlanetGroundSampler.SampleHeightAndNormal(midX, midZ, out _, out Vector3 midN);
            if (midN.y < 0.96f)
            {
                safeStep = Mathf.Min(safeStep, 0.75f);
            }

            int subDivs = Mathf.Clamp(Mathf.CeilToInt(dist / safeStep), 1, 96);
            int endIdx = includeEnd ? subDivs : subDivs - 1;
            for (int s = 1; s <= endIdx && ScratchViewPts.Count < MaxOutputPoints; s++)
            {
                float t = s / (float)subDivs;
                float wx = Mathf.Lerp(a.x, b.x, t);
                float wz = Mathf.Lerp(a.y, b.y, t);
                ScratchViewPts.Add(LiftPointToView(wx, wz, liftAlongNormal));
            }
        }

        private static void Flush(LineRenderer lr)
        {
            int n = ScratchViewPts.Count;
            lr.positionCount = n;
            for (int i = 0; i < n; i++)
            {
                lr.SetPosition(i, ScratchViewPts[i]);
            }
        }
    }
}
