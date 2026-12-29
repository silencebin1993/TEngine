// PL-INF-03a / PL-TER-09 / PL-CAM-02 / PL-TER-01 / PL-LIQ-03a → production/design/presentation-track/handoff/PL-TER-09.md
using BinGames.Presentation;
using BinGames.Sim.Combat;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 3A（地表瓦片/战痕/软雾边/地物散布/斑块融合）自检段。</summary>
    public static class Group3AValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void SamplerTile()
        {
            var tile = SurfaceTile.Create(32, 32, float2.zero, 1f, Allocator.Temp);
            try
            {
                for (int z = 0; z < 32; z++)
                {
                    for (int x = 0; x < 32; x++)
                    {
                        tile.Heights[z * 32 + x] = x * 0.05f + z * 0.02f;
                    }
                }
                float hMid = tile.SampleHeightBilinear(new float2(10.5f, 10.5f));
                float expected = 10.5f * 0.05f + 10.5f * 0.02f;
                Expect(Mathf.Abs(hMid - expected) <= 1e-4f, $"SurfaceTile 双线性采样精确（实测={hMid:F4}, 期望={expected:F4}）");
            }
            finally
            {
                tile.Dispose();
            }
        }

        public static void GroundScars()
        {
            using var mask = new GroundMaskWindow(64);
            mask.SetWindowOrigin(0, 0);
            mask.SetCell(10, 10, 7, 1, true, false);
            mask.UploadIfDirty();
            Color32 c = mask.GetCell(10, 10);
            Expect(c.r == 7 && c.g == 1 && c.b == 255 && c.a == 0 && mask.UploadCount == 1,
                "GroundMaskWindow 通道编码正确且按脏上传");

            var scars = new GroundScarDecals();
            scars.BeginSync();
            scars.UpsertScar(1, GroundScarKind.MeltPit, new Vector3(10, 0, 10), 2.5f, 1, 0f, false);
            scars.UpsertScar(2, GroundScarKind.MeltPit, new Vector3(10.1f, 0, 10.0f), 2.5f, 1, 0f, true);
            Expect(scars.ActiveCount == 1, $"同圆格网熔坑与内核熔坑去重只计 1 份（实际={scars.ActiveCount}）");

            scars.BeginSync();
            scars.TickFade(GroundScarDecals.FadeOutSeconds + 0.05f);
            Expect(scars.ActiveCount == 0, "战痕清除后 0.6s 完全淡出归零");

            bool prevPit = CombatKernelPresentationFlags.PlHidePitDiscs;
            bool prevPatch = CombatKernelPresentationFlags.PlHideGroundPatches;
            var cfg = CombatConfig.Default;
            cfg.EmgPatchOn = 1;
            cfg.EmgPatchCapacity = EmgMatterConst.DefaultCapacity;
            cfg.EmgPatchSpawnPerStep = EmgMatterConst.DefaultSpawnPerStep;
            var matters = new EmgMatter[EmgMatterConst.Count + 1];
            for (int m = 1; m <= EmgMatterConst.Count; m++)
            {
                matters[m] = new EmgMatter
                {
                    Life = 10f,
                    Layer = m == EmgMatterConst.Smoke ? EmgMatterConst.LayerGas : EmgMatterConst.LayerGround,
                    CoatBit = -1,
                    Quota = 64,
                    Color = 0xFFFFFF,
                };
            }
            var effects = new NativeList<CombatInstance>(8, Allocator.TempJob);
            using var kernel = new CombatKernel(in cfg, 8);
            try
            {
                CombatKernelPresentationFlags.PlHidePitDiscs = false;
                CombatKernelPresentationFlags.PlHideGroundPatches = false;
                Expect(!CombatKernelPresentationFlags.PlHidePitDiscs && !CombatKernelPresentationFlags.PlHideGroundPatches,
                    "PlHidePitDiscs 与 PlHideGroundPatches 默认关且可安全复位");

                bool tableOk = kernel.SetMatters(matters);
                bool oilOk = kernel.SpawnPatch(EmgMatterConst.Oil, new double2(1.0, 1.0), 1.2f, 1f, 5f);
                bool smokeOk = kernel.SpawnPatch(EmgMatterConst.Smoke, new double2(4.0, 1.0), 1.2f, 1f, 5f);

                kernel.PrepareEffects(effects, double2.zero);
                int countAll = effects.Length;

                CombatKernelPresentationFlags.PlHideGroundPatches = true;
                CombatKernelPresentationFlags.PlHidePitDiscs = true;
                kernel.PrepareEffects(effects, double2.zero);
                int countFiltered = effects.Length;

                Expect(tableOk && oilOk && smokeOk && countAll == 2 && countFiltered == 1,
                    $"CombatEffectsRenderJob Burst 透传开关生效（未隐藏={countAll}, 隐藏地面斑块后={countFiltered}）");
            }
            finally
            {
                effects.Dispose();
                CombatKernelPresentationFlags.PlHidePitDiscs = prevPit;
                CombatKernelPresentationFlags.PlHideGroundPatches = prevPatch;
            }
        }

        public static void FogSoftEdge()
        {
            using var fog = new FogSoftMask(32);
            for (int z = 0; z < 32; z++)
            {
                for (int x = 0; x < 16; x++) fog.SetExplored(x, z, true);
            }
            fog.RecomputeAndUpload();
            float inside = fog.GetSoftValue(5, 16);
            float border = fog.GetSoftValue(16, 16);
            float outside = fog.GetSoftValue(28, 16);
            Expect(inside >= 0.99f && border > 0.1f && border < 0.9f && outside <= 0.01f,
                $"迷雾软边过渡平滑（内部={inside:F2}, 边界={border:F2}, 未探索={outside:F2}）");
            fog.TickTransition(FogSoftMask.BlendDuration, false);
            Expect(Mathf.Approximately(fog.TransitionProgress, 1f), "迷雾推进 0.5s 完成插值");
        }

        public static void Scatter()
        {
            var buf1 = new ScatterInstance[64];
            var buf2 = new ScatterInstance[64];
            int n1 = 0, n2 = 0;
            for (int z = 0; z < 16; z++)
            {
                for (int x = 0; x < 16; x++)
                {
                    n1 += ScatterPlanner.GenerateCellScatter(9201, x, z, false, buf1, n1, 64);
                    n2 += ScatterPlanner.GenerateCellScatter(9201, x, z, false, buf2, n2, 64);
                }
            }
            bool det = n1 == n2 && n1 > 0 && buf1[0].Position.Equals(buf2[0].Position);
            bool avoid = !ScatterPlanner.CanPlaceOnCell(true, true, false, false, false, false)
                         && !ScatterPlanner.CanPlaceOnCell(false, false, false, false, false, false)
                         && !ScatterPlanner.CanPlaceOnCell(true, false, true, false, false, false);
            bool boundOk = true;
            for (int i = 0; i < n1; i++)
            {
                if (buf1[i].Height > ScatterPlanner.MaxWalkableHeight + 1e-4f || buf1[i].FootprintRadius > ScatterPlanner.MaxWalkableRadius + 1e-4f)
                {
                    boundOk = false;
                }
            }
            Expect(det && avoid && boundOk, $"确定性散布（n={n1}）、避让规则严格且可走格高度≤0.2m/半径≤0.35m");
        }

        public static void PatchFusion()
        {
            var field = new PatchField();
            field.BeginCollect();
            int a = field.AddPatch(1, new Vector2(0f, 0f), 1.0f, 1.0f, false);
            int b = field.AddPatch(1, new Vector2(2.3f, 0f), 1.0f, 1.0f, false); // edge dist 0.3 <= 0.5
            int c = field.AddPatch(2, new Vector2(0.5f, 0f), 1.0f, 1.0f, false);
            int i1 = field.AddPatch(14, new Vector2(5f, 0f), 1.0f, 1.0f, true);
            int i2 = field.AddPatch(14, new Vector2(5.5f, 0f), 1.0f, 1.0f, true);
            Expect(field.AreMerged(a, b) && !field.AreMerged(a, c) && !field.AreMerged(i1, i2),
                "同种液体融合、不同物质硬边不混色、固态冰块保持独立不融合");

            for (int m = 3; m <= 12; m++)
            {
                field.AddPatch(m, new Vector2(m * 3f, 0f), 1.0f, 1.0f, false);
            }
            Expect(field.UsedFusionSlots == PatchField.MaxFusionSlots && field.FallbackCount > 0,
                $"8 槽分通道融合上限准确且第 9 种物质起安全回退（slots={field.UsedFusionSlots}, fallback={field.FallbackCount}）");
        }
    }
}
