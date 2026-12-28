// PL-INF-03b / PL-TER-02 / PL-TER-05 / PL-TER-06
using BinGames.Presentation;
using GameLogic.Campaign.Regions;
using GameLogic.View.Presentation;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 4B（战役采样、微地形、建造格线贴合、远景环）自检段。</summary>
    public static class Group4BValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void CampaignSamplerTruth()
        {
            var sampler = new CampaignSurfaceSampler(32) { EnableMicroRelief = false };
            float hWalk = sampler.SampleHeight(new float2(12.3f, 4.7f), true);
            float hCliff = sampler.SampleHeight(new float2(12.3f, 4.7f), false, 3.2f);
            Expect(hWalk == 0f && Mathf.Abs(hCliff - 3.2f) < 1e-4f,
                "微地形关闭时可走格精确为 0，悬崖格返回生成高度");
        }

        public static void CampaignTileParity()
        {
            var sampler = new CampaignSurfaceSampler(32) { EnableMicroRelief = true, Seed = 9201 };
            var tile = SurfaceTile.Create(32, 32, new float2(-16, -16), 1f, Allocator.Temp);
            try
            {
                sampler.BakeTile(ref tile, new int2(0, 0), 32);
                int before = sampler.RebakeCount;
                sampler.BakeTile(ref tile, new int2(2, 2), 32); // 未超半窗口不重烘
                Expect(sampler.RebakeCount == before, "焦点未移动超半窗口时 0 次重烘");
                float expected = sampler.SampleHeight(new float2(0, 0), true);
                float baked = tile.Heights[16 * 32 + 16];
                Expect(Mathf.Abs(baked - expected) <= 1e-4f, $"烘片采样误差 <= 1e-4（实测={Mathf.Abs(baked - expected):E2}）");
            }
            finally
            {
                tile.Dispose();
            }
        }

        public static void MicroRelief()
        {
            float minH = 0f, maxH = -1f;
            bool structZero = true;
            for (int z = -20; z < 20; z++)
            {
                for (int x = -20; x < 20; x++)
                {
                    float h = BinGames.Presentation.MicroRelief.Sample(new float2(x * 0.7f, z * 0.7f), 9201, 0.12f, 1f, 0f);
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                    float hs = BinGames.Presentation.MicroRelief.Sample(new float2(x, z), 9201, 0.12f, 1f, 1f);
                    if (hs != 0f) structZero = false;
                }
            }
            Expect(minH >= -0.1201f && maxH <= 0.0001f && structZero,
                $"微地形严格向下凹 [-0.12,0] 且设施格为 0（min={minH:F3}, max={maxH:F3}）");
        }

        public static void BuildGridConform()
        {
            var grid = new BuildGridMesh();
            BuildGridVertex vOk = grid.SampleVertex(new float2(5, 5), -0.05f, true, true);
            BuildGridVertex vNo = grid.SampleVertex(new float2(6, 5), 2.0f, false, true);
            BuildGridVertex vOff = grid.SampleVertex(new float2(5, 5), 0f, true, false);
            Expect(Mathf.Abs(vOk.Position.y - (-0.05f + 0.02f)) <= 0.005f, "格线顶点贴合地表 +0.02m");
            Expect(vNo.Alpha <= BuildGridMesh.UnbuildableMaxAlpha + 0.001f && vNo.DiagonalHatch,
                "不可建格透明度 <= 0.2 且带 45° 斜纹");
            Expect(vOff.Alpha == 0f, "BuildGridLinesEnabled 关时隐藏");
            Expect(WorldTerrainOverlay.PlLocalGridHook == null, "S-40 PlLocalGridHook 默认 null");
        }

        public static void FarRing()
        {
            var ring = new BinGames.Presentation.FarRing();
            bool r1 = ring.UpdateWindowChunk(0, 0, false);
            bool r2 = ring.UpdateWindowChunk(0, 0, false);
            Expect(r1 && !r2 && ring.RebuildCount == 1 && ring.EstimatedBytes <= BinGames.Presentation.FarRing.MaxMemoryBytes,
                "远景环仅在换块时重建且内存 <= 8MB");
            ring.UpdateWindowChunk(0, 0, true);
            Expect(!ring.Visible, "战略地图打开时远景环隐藏");
            float2 v = ring.ToViewSpace(new float2(4100f, 4096f), new float2(4096f, 4096f));
            Expect(Mathf.Abs(v.x - 4f) < 1e-4f && Mathf.Abs(v.y) < 1e-4f, "原点平移 4096 后视图空间精确一致");
        }
    }
}
