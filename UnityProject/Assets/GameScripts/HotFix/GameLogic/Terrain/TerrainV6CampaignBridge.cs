using System;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign;
using GameLogic.Campaign.Grid;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 战役主线到 GenV6 的零侵入灰度桥接入口。
    /// - EnableGenV6VisualInCampaign 默认开启：正式战役地面画面统一使用 GenV6 3D URP 渲染器（含 3 级 LOD 与真水体）；
    /// - EnableGenV6ForPlayerNewGame 默认开启：主菜单玩家点击新游戏自动启用 GenV6 规则；
    /// - EnableGenV6ForNewCampaign 保持 false：确保程序化回归和 v1~v5 老存档与历史测试逐字节零退化。
    /// </summary>
    public static class TerrainV6CampaignBridge
    {
        public static bool EnableGenV6VisualInCampaign { get; set; } = true;
        public static bool EnableGenV6ForPlayerNewGame { get; set; } = true;
        public static bool EnableGenV6ForNewCampaign { get; set; } = false;

        public static bool ShouldUseGenV6(int generatorVersion)
        {
            return generatorVersion >= TerrainV6Const.MinVersion || EnableGenV6ForNewCampaign;
        }

        public static bool ShouldUseGenV6Terrain(CampaignState state)
        {
            if (state == null) return false;
            if (state.Grid != null && string.Equals(state.Grid.TerrainSourceId, TerrainV6GridSource.Id, StringComparison.Ordinal))
            {
                return true;
            }
            return state.World != null && ShouldUseGenV6(state.World.GeneratorVersion);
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

        public static PlanetRuntimeContext GetOrCreateCampaignContext(CampaignState state, string planetId = "earth")
        {
            int seed = state?.World != null ? state.World.WorldSeed : (state?.RandomSeed ?? 1);
            int coreX = state?.Grid != null ? state.Grid.CorePivotX : 0;
            int coreY = state?.Grid != null ? state.Grid.CorePivotY : 0;
            bool startGuarantee = state?.World == null || !state.World.NoStartGuarantee;
            return PlanetRuntimeRegistry.GetOrCreate(planetId, unchecked((uint)seed), coreX, coreY, startGuarantee);
        }

        public static ushort[] BuildNavTableForGenV6()
        {
            return TerrainV6GridSource.BuildNavTerrainCellTable();
        }

        public static void BindPlanetArtPack(string planetId, PlanetArtPack pack, TerrainVisualMode mode = TerrainVisualMode.Formal)
        {
            if (string.IsNullOrEmpty(planetId)) planetId = "earth";
            if (pack == null)
            {
                PlanetRuntimeRegistry.ClearVisualTheme(planetId);
                return;
            }
            var resolver = new TerrainVisualThemeResolver(planetId, pack, mode);
            PlanetRuntimeRegistry.BindVisualTheme(planetId, resolver);
        }

        public static void ClearPlanetArtPack(string planetId = "earth")
        {
            PlanetRuntimeRegistry.ClearVisualTheme(string.IsNullOrEmpty(planetId) ? "earth" : planetId);
        }
    }
}
