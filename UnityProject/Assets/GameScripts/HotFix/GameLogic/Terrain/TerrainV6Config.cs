using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainGenV6;
using GameConfig.fg;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 星球级配置编译包（优先从 Luban fg.TbPlanet* 6 表读取；在无 ConfigSystem 的测试/EditMode 下支持内置默认构建）。
    /// </summary>
    public sealed class CompiledPlanetGenData
    {
        public string PlanetId;
        public string PipelineId;
        public string YooTag;
        public string ArtPackAddress;
        public PlanetGenConfigBlittable Config;
        public BiomeRuleBlittable[] Biomes;
        public GenPassDesc[] Passes;
        public ConstraintRuleBlittable[] Constraints;
        public Dictionary<byte, PaletteRuleEntry> PaletteByCode;
    }

    public struct PaletteRuleEntry
    {
        public byte PrimarySlice;
        public byte SecondarySlice;
        public string WhiteboxHex;
        public bool Destructible;
        public byte DestroyToCode;
        public byte NavBlockMask;
    }

    /// <summary>
    /// Luban 新 6 表（TbPlanet / TbBiome / TbGenPipeline / TbGenPass / TbGenConstraint / TbPlanetTerrainPalette）读取与编译器。
    /// </summary>
    public static class TerrainV6Config
    {
        public static int Revision { get; private set; } = 1;

        public static void BumpRevision() => Revision++;

        public static CompiledPlanetGenData LoadOrBuildDefault(string planetId, uint worldSeed, int coreX = 0, int coreY = 0, bool startGuarantee = true)
        {
            string pid = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            if (TryLoadFromLuban(pid, worldSeed, coreX, coreY, startGuarantee, out CompiledPlanetGenData data))
            {
                return data;
            }
            return BuildBuiltInDefault(pid, worldSeed, coreX, coreY, startGuarantee);
        }

        public static bool TryLoadFromLuban(
            string planetId,
            uint worldSeed,
            int coreX,
            int coreY,
            bool startGuarantee,
            out CompiledPlanetGenData result)
        {
            result = null;
            GameConfig.Tables tables;
            try
            {
                tables = ConfigSystem.Instance?.Tables;
            }
            catch
            {
                return false;
            }

            if (tables == null || tables.TbPlanet == null || tables.TbBiome == null ||
                tables.TbGenPipeline == null || tables.TbGenPass == null ||
                tables.TbGenConstraint == null || tables.TbPlanetTerrainPalette == null)
            {
                return false;
            }

            Planet planetRow = tables.TbPlanet.GetOrDefault(planetId);
            if (planetRow == null) return false;

            GenPipeline pipeRow = tables.TbGenPipeline.GetOrDefault(planetRow.PipelineId);
            int pipeSalt = pipeRow != null ? pipeRow.HashSalt : 601;

            var biomes = new List<BiomeRuleBlittable>();
            foreach (Biome b in tables.TbBiome.DataList)
            {
                if (b.BiomeSet != planetRow.BiomeSet) continue;
                biomes.Add(new BiomeRuleBlittable
                {
                    BiomeId = (byte)b.BiomeId,
                    ArenaTemplateId = (byte)b.ArenaTemplateId,
                    RoadStyle = (byte)b.RoadStyle,
                    RuntimeActivationOnly = (byte)(b.RuntimeActivationOnly != 0 ? 1 : 0),
                    HeightBaseQ8 = (short)b.HeightBaseQ8,
                    HeightAmpQ8 = (short)b.HeightAmpQ8,
                    TerraceStepQ8 = (short)b.TerraceStepQ8,
                    MacroFreqQ = b.MacroFreqQ,
                    MesoFreqQ = b.MesoFreqQ,
                    CliffRatioPermille = (ushort)b.CliffRatioPermille,
                    LowCliffRatioPermille = (ushort)b.LowCliffRatioPermille,
                    WaterRatioPermille = (ushort)b.WaterRatioPermille,
                    RuinMeltablePermille = (ushort)b.RuinMeltablePermille,
                    CoverClusterDensity = (byte)b.CoverClusterDensity,
                    HazardWeight = (byte)b.HazardWeight,
                });
            }

            var passes = new List<GenPassDesc>();
            foreach (GenPass p in tables.TbGenPass.DataList)
            {
                if (p.PipelineId != planetRow.PipelineId) continue;
                passes.Add(new GenPassDesc
                {
                    Order = p.Order,
                    Stage = ParseStage(p.Stage),
                    Op = ParsePassOp(p.PassOp),
                    Enabled = (byte)(p.Enabled != 0 ? 1 : 0),
                    ProtectMask = (WriteProtectMask)p.WriteProtectMask,
                    Salt = unchecked((uint)p.Salt),
                    P0 = p.P0,
                    P1 = p.P1,
                    P2 = p.P2,
                    P3 = p.P3,
                });
            }
            passes.Sort((a, b) => a.Order.CompareTo(b.Order));

            var constraints = new List<ConstraintRuleBlittable>();
            foreach (GenConstraint c in tables.TbGenConstraint.DataList)
            {
                if (c.ConstraintSet != planetRow.ConstraintSet) continue;
                constraints.Add(new ConstraintRuleBlittable
                {
                    RuleIndex = ParseRuleIndex(c.RuleId),
                    Enabled = (byte)(c.Enabled != 0 ? 1 : 0),
                    RepairTier = ParseRepairTier(c.RepairTier),
                    MaxAttempts = (byte)c.MaxAttempts,
                    MinValue = c.MinValue,
                });
            }

            var palette = new Dictionary<byte, PaletteRuleEntry>();
            foreach (PlanetTerrainPalette pal in tables.TbPlanetTerrainPalette.DataList)
            {
                if (pal.PlanetId != planetId) continue;
                palette[(byte)pal.TerrainCode] = new PaletteRuleEntry
                {
                    PrimarySlice = (byte)pal.PrimarySlice,
                    SecondarySlice = (byte)pal.SecondarySlice,
                    WhiteboxHex = pal.WhiteboxHex,
                    Destructible = pal.Destructible != 0,
                    DestroyToCode = (byte)pal.DestroyToCode,
                    NavBlockMask = (byte)pal.NavBlockMask,
                };
            }

            bool hasOcean = planetRow.OceanSectorMaxDeg > planetRow.OceanSectorMinDeg;
            result = new CompiledPlanetGenData
            {
                PlanetId = planetId,
                PipelineId = planetRow.PipelineId,
                YooTag = planetRow.YooTag,
                ArtPackAddress = planetRow.ArtPackAddress,
                Config = new PlanetGenConfigBlittable
                {
                    WorldSeed = worldSeed,
                    PlanetSalt = unchecked((uint)planetRow.SurfaceSalt),
                    GenVersion = Math.Max(TerrainV6Const.MinVersion, planetRow.GenVersion),
                    PipelineSalt = pipeSalt,
                    CoordLimit = 1000000,
                    OceanMinDeg = planetRow.OceanSectorMinDeg,
                    OceanMaxDeg = planetRow.OceanSectorMaxDeg,
                    SeaLevelQ8 = planetRow.SeaLevelQ8,
                    GravityQ16 = planetRow.GravityQ16,
                    CoreX = coreX,
                    CoreY = coreY,
                    StartGuaranteeEnabled = (byte)(startGuarantee ? 1 : 0),
                    HasOcean = (byte)(hasOcean ? 1 : 0),
                    DefaultBiomeId = 0,
                    FringeBiomeId = (byte)(hasOcean ? 6 : 3),
                    OceanBiomeId = (byte)(hasOcean ? 7 : 0),
                },
                Biomes = biomes.ToArray(),
                Passes = passes.ToArray(),
                Constraints = constraints.ToArray(),
                PaletteByCode = palette,
            };
            return true;
        }

        /// <summary>无 Luban 环境（或 EditMode 独立 QA）下的内置同构配置。</summary>
        public static CompiledPlanetGenData BuildBuiltInDefault(string planetId, uint worldSeed, int coreX = 0, int coreY = 0, bool startGuarantee = true)
        {
            bool isVulcan = string.Equals(planetId, "vulcan_forge", StringComparison.OrdinalIgnoreCase);
            var cfg = new PlanetGenConfigBlittable
            {
                WorldSeed = worldSeed,
                PlanetSalt = isVulcan ? 201u : 1u,
                GenVersion = 6,
                PipelineSalt = isVulcan ? 701 : 601,
                CoordLimit = 1000000,
                OceanMinDeg = isVulcan ? 0 : 75,
                OceanMaxDeg = isVulcan ? 0 : 105,
                SeaLevelQ8 = isVulcan ? -256 : 0,
                GravityQ16 = isVulcan ? 78643 : 65536,
                CoreX = coreX,
                CoreY = coreY,
                StartGuaranteeEnabled = (byte)(startGuarantee ? 1 : 0),
                HasOcean = (byte)(isVulcan ? 0 : 1),
                DefaultBiomeId = 0,
                FringeBiomeId = (byte)(isVulcan ? 3 : 6),
                OceanBiomeId = (byte)(isVulcan ? 0 : 7),
            };

            BiomeRuleBlittable[] biomes = isVulcan
                ? new[]
                {
                    new BiomeRuleBlittable { BiomeId = 0, TerraceStepQ8 = 512, MacroFreqQ = 18, MesoFreqQ = 44, CliffRatioPermille = 120, LowCliffRatioPermille = 60, WaterRatioPermille = 60, RuinMeltablePermille = 140 },
                    new BiomeRuleBlittable { BiomeId = 1, TerraceStepQ8 = 512, MacroFreqQ = 22, MesoFreqQ = 50, CliffRatioPermille = 180, LowCliffRatioPermille = 80, WaterRatioPermille = 200, RuinMeltablePermille = 220 },
                    new BiomeRuleBlittable { BiomeId = 2, TerraceStepQ8 = 512, MacroFreqQ = 20, MesoFreqQ = 46, CliffRatioPermille = 140, LowCliffRatioPermille = 70, WaterRatioPermille = 80, RuinMeltablePermille = 160 },
                    new BiomeRuleBlittable { BiomeId = 3, TerraceStepQ8 = 512, MacroFreqQ = 14, MesoFreqQ = 38, CliffRatioPermille = 95, LowCliffRatioPermille = 45, WaterRatioPermille = 40, RuinMeltablePermille = 100 },
                }
                : new[]
                {
                    new BiomeRuleBlittable { BiomeId = 0, TerraceStepQ8 = 512, MacroFreqQ = 16, MesoFreqQ = 40, CliffRatioPermille = 75, LowCliffRatioPermille = 30, WaterRatioPermille = 90, RuinMeltablePermille = 80 },
                    new BiomeRuleBlittable { BiomeId = 1, TerraceStepQ8 = 512, MacroFreqQ = 20, MesoFreqQ = 48, CliffRatioPermille = 130, LowCliffRatioPermille = 55, WaterRatioPermille = 60, RuinMeltablePermille = 260 },
                    new BiomeRuleBlittable { BiomeId = 2, TerraceStepQ8 = 512, MacroFreqQ = 18, MesoFreqQ = 44, CliffRatioPermille = 150, LowCliffRatioPermille = 65, WaterRatioPermille = 50, RuinMeltablePermille = 140 },
                    new BiomeRuleBlittable { BiomeId = 3, TerraceStepQ8 = 512, MacroFreqQ = 14, MesoFreqQ = 36, CliffRatioPermille = 55, LowCliffRatioPermille = 25, WaterRatioPermille = 280, RuinMeltablePermille = 70 },
                    new BiomeRuleBlittable { BiomeId = 4, TerraceStepQ8 = 512, MacroFreqQ = 22, MesoFreqQ = 52, CliffRatioPermille = 110, LowCliffRatioPermille = 110, WaterRatioPermille = 75, RuinMeltablePermille = 180 },
                    new BiomeRuleBlittable { BiomeId = 5, TerraceStepQ8 = 512, MacroFreqQ = 16, MesoFreqQ = 40, CliffRatioPermille = 80, LowCliffRatioPermille = 40, WaterRatioPermille = 120, RuinMeltablePermille = 150, RuntimeActivationOnly = 1 },
                    new BiomeRuleBlittable { BiomeId = 6, TerraceStepQ8 = 512, MacroFreqQ = 16, MesoFreqQ = 42, CliffRatioPermille = 110, LowCliffRatioPermille = 50, WaterRatioPermille = 95, RuinMeltablePermille = 110 },
                    new BiomeRuleBlittable { BiomeId = 7, TerraceStepQ8 = 512, MacroFreqQ = 12, MesoFreqQ = 32, CliffRatioPermille = 20, LowCliffRatioPermille = 10, WaterRatioPermille = 820, RuinMeltablePermille = 20 },
                    new BiomeRuleBlittable { BiomeId = 8, TerraceStepQ8 = 512, MacroFreqQ = 14, MesoFreqQ = 38, CliffRatioPermille = 140, LowCliffRatioPermille = 60, WaterRatioPermille = 240, RuinMeltablePermille = 120 },
                    new BiomeRuleBlittable { BiomeId = 9, TerraceStepQ8 = 512, MacroFreqQ = 14, MesoFreqQ = 36, CliffRatioPermille = 65, LowCliffRatioPermille = 25, WaterRatioPermille = 110, RuinMeltablePermille = 75 },
                    new BiomeRuleBlittable { BiomeId = 10, TerraceStepQ8 = 512, MacroFreqQ = 18, MesoFreqQ = 46, CliffRatioPermille = 210, LowCliffRatioPermille = 90, WaterRatioPermille = 120, RuinMeltablePermille = 40 },
                    new BiomeRuleBlittable { BiomeId = 11, TerraceStepQ8 = 512, MacroFreqQ = 18, MesoFreqQ = 44, CliffRatioPermille = 195, LowCliffRatioPermille = 85, WaterRatioPermille = 0, RuinMeltablePermille = 50 },
                };

            return new CompiledPlanetGenData
            {
                PlanetId = string.IsNullOrEmpty(planetId) ? "earth" : planetId,
                PipelineId = isVulcan ? "pipe_vulcan_v1" : "pipe_earth_v6",
                YooTag = $"planet_{(string.IsNullOrEmpty(planetId) ? "earth" : planetId)}",
                ArtPackAddress = $"planet_{(string.IsNullOrEmpty(planetId) ? "earth" : planetId)}_artpack",
                Config = cfg,
                Biomes = biomes,
                Passes = Array.Empty<GenPassDesc>(),
                Constraints = Array.Empty<ConstraintRuleBlittable>(),
                PaletteByCode = new Dictionary<byte, PaletteRuleEntry>(),
            };
        }

        private static GenStage ParseStage(string stage)
        {
            if (string.Equals(stage, "Meso", StringComparison.OrdinalIgnoreCase)) return GenStage.Meso;
            if (string.Equals(stage, "Micro", StringComparison.OrdinalIgnoreCase)) return GenStage.Micro;
            return GenStage.Macro;
        }

        private static GenPassOp ParsePassOp(string op)
        {
            return Enum.TryParse(op, true, out GenPassOp parsed) ? parsed : GenPassOp.FbmElevation;
        }

        private static byte ParseRuleIndex(string ruleId)
        {
            if (string.IsNullOrEmpty(ruleId)) return 1;
            int idx = ruleId.IndexOf('-');
            if (idx >= 0 && byte.TryParse(ruleId.Substring(idx + 1), out byte v)) return v;
            return 1;
        }

        private static byte ParseRepairTier(string tier)
        {
            if (string.Equals(tier, "Reroll", StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(tier, "Fallback", StringComparison.OrdinalIgnoreCase)) return 3;
            return 1;
        }
    }
}
