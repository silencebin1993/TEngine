// PL-LOG-01b / PL-LOG-01a / PL-MAT-03
using BinGames.Presentation;
using GameLogic.Campaign.Regions;
using GameLogic.View.Presentation;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 3C（管线流体、传送带近景弧线与起伏、选中圈与建造幽灵）自检段。</summary>
    public static class Group3CValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void LogPipeFlow()
        {
            var ov = new PipeFlowOverlay { Enabled = true };
            ov.UpdateLayoutIfChanged(100);
            ov.SetNetworkFlow(0, 1, 1.0f, true, false);
            ov.SetNetworkFlow(1, 2, 0.5f, true, true);
            ov.SetNetworkFlow(2, 3, 1.0f, false, false);

            for (int i = 0; i < 60; i++) ov.Step(1f / 60f);
            ov.TryGetNet(0, out PipeNetFlowState n0);
            ov.TryGetNet(1, out PipeNetFlowState n1);
            ov.TryGetNet(2, out PipeNetFlowState n2);

            Expect(n0.Phase > 0f && Mathf.Abs(n1.Phase / n0.Phase - 0.5f) <= 0.1f,
                $"管线脉冲速度随流量成正比（满流={n0.Phase:F2}, 半流={n1.Phase:F2}）");
            Expect(n2.Phase == 0f && Mathf.Abs(n2.DimFactor - PipeFlowOverlay.NoSupplyDim) < 0.01f,
                "断供管网脉冲归零且压暗 30%");

            float pBeforePause = n0.Phase;
            for (int i = 0; i < 60; i++) ov.Step(0f);
            ov.TryGetNet(0, out n0);
            Expect(n0.Phase == pBeforePause, "暂停 60 帧管线脉冲相位完全冻结");

            int rebuildBefore = ov.LayoutRebuildCount;
            for (int i = 0; i < 600; i++) ov.UpdateLayoutIfChanged(100);
            Expect(ov.LayoutRebuildCount == rebuildBefore, "布局不变 600 帧重建次数 = 0");
        }

        public static void LogBeltDetail()
        {
            var ov = new BeltDetailOverlay { Enabled = true };
            ov.UpdateCornerTableIfChanged(10, 12345);
            int before = ov.CornerRebuildCount;
            for (int i = 0; i < 600; i++) ov.UpdateCornerTableIfChanged(10, 12345);
            Expect(ov.CornerRebuildCount == before, "传送带布局不变 600 帧拐角表重建 = 0");

            float maxErr = 0f;
            float2 center = new float2(5f, 5f);
            for (int i = 0; i <= 20; i++)
            {
                float2 p = BeltDetailOverlay.EvaluateCornerArc(center, 0f, math.PI * 0.5f, i / 20f);
                float err = math.abs(math.distance(p, center) - BeltDetailOverlay.CornerRadius);
                if (err > maxErr) maxErr = err;
            }
            Expect(maxErr <= 0.05f, $"拐角弧线轨迹到弧心距离恒为 0.5 格（最大误差={maxErr:F5}）");

            float b0 = BeltDetailOverlay.EvaluateRollerBob(7, 1.0);
            float b1 = BeltDetailOverlay.EvaluateRollerBob(7, 1.0);
            Expect(Mathf.Abs(b0) <= 0.012f && b0 == b1, $"滚轮起伏 <= 0.012m 且暂停冻结（bob={b0:F5}）");
        }

        public static void MatIndicators()
        {
            var sel = new SelectionDecalRenderer { Enabled = true };
            sel.SubmitSelection(100);
            Expect(sel.ActiveRingCount == 100 && sel.LastDrawCalls == 1, "选中 100 台单位仅合并 1 次绘制");
            Expect(SelectionDecalRenderer.LineStyleOf(IndicatorFaction.Ally) == 0f
                   && SelectionDecalRenderer.LineStyleOf(IndicatorFaction.Enemy) == 1f
                   && SelectionDecalRenderer.LineStyleOf(IndicatorFaction.Neutral) == 2f,
                "三方线型（实/虚/点）色盲安全区分");

            var ghost = new BuildGhostView { Enabled = true };
            ghost.SetPreview(new Vector3(10, 0, 10), false, 3);
            Expect(!ghost.IsLegal && ghost.HasStripes && ghost.ShowCross && ghost.IllegalCellCount == 3,
                "非法建造幽灵启用斜纹+叉并准确计数非法格=3");
            ghost.Step(0.06f);
            Expect(Vector3.Distance(ghost.CurrentPos, new Vector3(10, 0, 10)) <= 0.01f,
                "建造幽灵 0.06s 内完成平滑吸附");
            Expect(!RegionSquadCommandSystem.PresentationOverride && !HomeValleyBuildMode.PresentationOverride,
                "S-36/S-37 PresentationOverride 默认均为 false");
        }
    }
}
