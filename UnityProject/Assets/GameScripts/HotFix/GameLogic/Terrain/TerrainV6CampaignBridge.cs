using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign.Grid;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 战役主线到 GenV6 的零侵入灰度桥接入口。
    /// 默认保持 EnableGenV6ForNewCampaign=false（确保 v1~v5 老存档与现有回归零改动），
    /// 随时可按 WorldGenVersion >= 6 或灰度开关接管新开局与多星球切换。
    /// </summary>
    public static class TerrainV6CampaignBridge
    {
        public static bool EnableGenV6ForNewCampaign { get; set; } = false;

        public static bool ShouldUseGenV6(int generatorVersion)
        {
            return generatorVersion >= TerrainV6Const.MinVersion || EnableGenV6ForNewCampaign;
        }

        public static IGridTerrainSource CreateSourceForPlanet(
            string planetId,
            int worldSeed,
            int coreX,
            int coreY,
            bool startGuarantee = true)
        {
            PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate(
                planetId,
                unchecked((uint)worldSeed),
                coreX,
                coreY,
                startGuarantee);
            return ctx.Source;
        }

        public static ushort[] BuildNavTableForGenV6()
        {
            return TerrainV6GridSource.BuildNavTerrainCellTable();
        }

        public static void BindPlanetArtPack(string planetId, PlanetArtPack pack, TerrainVisualMode mode = TerrainVisualMode.Formal)
        {
            if (string.IsNullOrEmpty(planetId)) planetId = "earth";
            var resolver = new TerrainVisualThemeResolver(planetId, pack, mode);
            PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate(planetId, 1u);
            ctx.BindVisualTheme(resolver);
        }
    }
}
