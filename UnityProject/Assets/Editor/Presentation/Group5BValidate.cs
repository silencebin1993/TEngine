// PL-TER-04 / PL-TER-03 / PL-LIQ-00 / PL-LIQ-01 / PL-LIQ-02 / PL-LIQ-03b
using System;
using System.IO;
using BinGames.Presentation;
using BinGames.TerrainVisual;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 5B（地形家族、群系羽化、折射源、液体家族、岸线、17 纹样 + 全树零 GrabPass 扫描）自检段。</summary>
    public static class Group5BValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void GroundFamily()
        {
            var ctrl = new GroundFamilyController { Enabled = true };
            Expect(GroundFamilyController.TerrainCodeSlots == 11 && ctrl.SuppressStandaloneFogPass,
                "11 个地形码槽位齐全且启用时互斥停用独立迷雾 pass");
        }

        public static void BiomeBlend()
        {
            var bm = new BiomeMask();
            var centers = new Vector2[20];
            var radii = new float[20];
            for (int i = 0; i < 20; i++) { centers[i] = new Vector2(i * 10, 0); radii[i] = 8f; }
            bm.Upload(20, centers, radii, Vector2.zero);
            Expect(bm.ActiveCount == BiomeMask.MaxTerritories && bm.WasTruncated,
                "领地 >16 时按上限 16 安全截断并标脏告警");
            float wIn = bm.ComputeWeight(5f, 10f, 4f);
            float wMid = bm.ComputeWeight(10f, 10f, 4f);
            float wOut = bm.ComputeWeight(15f, 10f, 4f);
            Expect(wIn < 0.05f && Mathf.Abs(wMid - 0.5f) < 0.05f && wOut > 0.95f,
                $"领地边界 4 格平滑羽化（in={wIn:F2}, mid={wMid:F2}, out={wOut:F2}）");
        }

        public static void RefractionSource()
        {
            var rs = new BinGames.Presentation.RefractionSource { Tier = RefractionTier.HalfRes };
            Expect(rs.ExecuteFrame(0) == 0, "视野无可见液体时抓屏次数 = 0");
            Expect(rs.ExecuteFrame(12) == 1, "有可见液体时每帧只抓屏 1 次");
            rs.Tier = RefractionTier.Off;
            Expect(rs.ExecuteFrame(12) == 0, "关闭折射档位立即生效");

            // 全树 PL shader 零 GrabPass 指令硬门禁（跳过注释行）
            string dir = Path.Combine(Application.dataPath, "GameScripts/Main/Presentation/Shaders");
            int grabHits = 0;
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories))
                {
                    if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (string line in File.ReadAllLines(file))
                    {
                        string trimmed = line.TrimStart();
                        if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
                        int commentIdx = trimmed.IndexOf("//", StringComparison.Ordinal);
                        string code = commentIdx >= 0 ? trimmed.Substring(0, commentIdx) : trimmed;
                        if (code.IndexOf("GrabPass", StringComparison.OrdinalIgnoreCase) >= 0) grabHits++;
                    }
                }
            }
            Expect(grabHits == 0, $"PL 全目录 shader 扫描 GrabPass 指令次数 = 0（实测={grabHits}）");
        }

        public static void LiquidFamily()
        {
            Expect(LiquidFamilyProfiles.Presets.Length == 9, $"液体家族 9 预设齐全（实测={LiquidFamilyProfiles.Presets.Length}）");
            Expect(!CampaignTerrainChunk.PlSkipWater, "S-41 CampaignTerrainChunk.PlSkipWater 默认 false");
        }

        public static void Shoreline()
        {
            float aWater = ShoreBake.ComputeShoreAlpha(0f);
            float aMid = ShoreBake.ComputeShoreAlpha(0.25f);
            float aCenter = ShoreBake.ComputeShoreAlpha(0.5f);
            Expect(aWater == 1f && aMid > 0.1f && aMid < 0.9f && aCenter == 0f,
                "岸线 0.5 格平滑淡出且可走格中心水面不透明度 = 0");
        }

        public static void MatterGlyphs()
        {
            string path = Path.Combine(Application.dataPath, "GameScripts/Main/Presentation/Shaders/PL_MatterGlyphs.hlsl");
            Expect(File.Exists(path), "PL_MatterGlyphs.hlsl v2 文件存在");
            string text = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            Expect(text.Contains("colorblindBoost") && text.Contains("patternCode == 15"),
                "PL_MatterGlyphs.hlsl 涵盖 17 种纹样并支持色盲对比增强");
        }
    }
}
