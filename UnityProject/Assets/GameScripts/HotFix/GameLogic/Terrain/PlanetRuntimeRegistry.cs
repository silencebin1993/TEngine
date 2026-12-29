using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using TEngine;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 单个星球运行时上下文（解耦原 EarthSurfaceId 单星硬编码，每颗星球独立管理配置、生成源与视觉主题）。
    /// </summary>
    public sealed class PlanetRuntimeContext : IDisposable
    {
        public readonly string PlanetId;
        public CompiledPlanetGenData PlanetData { get; private set; }
        public TerrainV6GridSource Source { get; private set; }
        public ITerrainVisualTheme VisualTheme { get; private set; }
        public bool WhiteTideActivated { get; private set; }
        public int Revision { get; private set; }

        public PlanetRuntimeContext(CompiledPlanetGenData data, ITerrainVisualTheme theme = null)
        {
            PlanetId = data.PlanetId;
            PlanetData = data;
            Source = new TerrainV6GridSource(data);
            VisualTheme = theme ?? new TerrainVisualThemeResolver(PlanetId, null, TerrainVisualMode.Whitebox);
            Revision = TerrainV6Config.Revision;
        }

        public void BindVisualTheme(ITerrainVisualTheme theme)
        {
            VisualTheme = theme ?? new TerrainVisualThemeResolver(PlanetId, null, TerrainVisualMode.Whitebox);
        }

        /// <summary>
        /// 第三幕白潮着陆激活事件（严守 FGR-GEN-041：激活前生成期绝不出现 BiomeId=5）。
        /// </summary>
        public void ActivateWhiteTideBeachhead()
        {
            if (WhiteTideActivated) return;
            if (Source.Plan.TryGetWhiteTideReserve(out int cx, out int cy, out int r))
            {
                WhiteTideActivated = true;
                Source.Plan.SetWhiteTideActive(true, cx, cy, r);
                Source.ClearChunkCache();
                Revision++;
            }
        }

        /// <summary>
        /// FG19 I-07 防软锁写回门禁：核心保护环(R12)与唯一主干道禁止写入破坏性熔坑/阻塞地形。
        /// </summary>
        public bool CanModifyTerrainCell(int wx, int wy, byte newTerrainCode)
        {
            long dx = wx - PlanetData.Config.CoreX;
            long dy = wy - PlanetData.Config.CoreY;
            if (dx * dx + dy * dy <= 12L * 12L)
            {
                // 核心 R12 保护环禁止被熔坑/悬崖软锁
                if (newTerrainCode == TerrainCodeV6.Meltpit || newTerrainCode == TerrainCodeV6.Cliff)
                {
                    return false;
                }
            }

            if (Source.SampleSemantic(wx, wy, out byte currentCode, out ChunkSemanticCell sem))
            {
                if (currentCode == TerrainCodeV6.Road && newTerrainCode == TerrainCodeV6.Meltpit)
                {
                    return false;
                }
                if ((sem.TacticalFlags & TacticalFlagBits.MainCorridor) != 0 &&
                    (newTerrainCode == TerrainCodeV6.Meltpit || newTerrainCode == TerrainCodeV6.Cliff))
                {
                    return false;
                }
                if (newTerrainCode == TerrainCodeV6.Meltpit && !TerrainV6NavMeta.IsMeltable(currentCode))
                {
                    return false;
                }
            }
            return true;
        }

        public void Rebuild(CompiledPlanetGenData newData)
        {
            bool wasWt = WhiteTideActivated;
            Source?.Dispose();
            PlanetData = newData;
            Source = new TerrainV6GridSource(newData);
            WhiteTideActivated = false;
            if (wasWt)
            {
                ActivateWhiteTideBeachhead();
            }
            Revision = TerrainV6Config.Revision;
        }

        public void Dispose()
        {
            Source?.Dispose();
            Source = null;
        }
    }

    /// <summary>
    /// 多星球动态地形运行时注册表（完全独立于旧 EarthSurfaceId 单例链路）。
    /// </summary>
    public static class PlanetRuntimeRegistry
    {
        private static readonly Dictionary<string, PlanetRuntimeContext> _contexts =
            new Dictionary<string, PlanetRuntimeContext>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ITerrainVisualTheme> _pendingThemes =
            new Dictionary<string, ITerrainVisualTheme>(StringComparer.OrdinalIgnoreCase);

        public static string ActivePlanetId { get; private set; } = "earth";

        public static bool TryGet(string planetId, out PlanetRuntimeContext ctx)
        {
            string pid = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            return _contexts.TryGetValue(pid, out ctx);
        }

        /// <summary>
        /// 绑定星球视觉主题：若上下文已存在则就地更新主题（绝不修改种子/核心或触发 Rebuild）；
        /// 若尚未创建则缓存为待绑定主题，待该星上下文首次创建时自动应用。
        /// </summary>
        public static void BindVisualTheme(string planetId, ITerrainVisualTheme theme)
        {
            string pid = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            if (theme == null)
            {
                _pendingThemes.Remove(pid);
            }
            else
            {
                _pendingThemes[pid] = theme;
            }
            if (_contexts.TryGetValue(pid, out PlanetRuntimeContext ctx))
            {
                ctx.BindVisualTheme(theme);
            }
        }

        /// <summary>清除已卸载的视觉主题引用，防止重进战役时持有悬空美术包。</summary>
        public static void ClearVisualTheme(string planetId)
        {
            BindVisualTheme(planetId, null);
        }

        public static PlanetRuntimeContext GetOrCreate(string planetId, uint worldSeed, int coreX = 0, int coreY = 0, bool startGuarantee = true)
        {
            string pid = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            if (_contexts.TryGetValue(pid, out PlanetRuntimeContext ctx))
            {
                if (ctx.PlanetData.Config.WorldSeed == worldSeed &&
                    ctx.PlanetData.Config.CoreX == coreX &&
                    ctx.PlanetData.Config.CoreY == coreY &&
                    ctx.Revision == TerrainV6Config.Revision)
                {
                    return ctx;
                }
                ctx.Rebuild(TerrainV6Config.LoadOrBuildDefault(pid, worldSeed, coreX, coreY, startGuarantee));
                return ctx;
            }

            CompiledPlanetGenData data = TerrainV6Config.LoadOrBuildDefault(pid, worldSeed, coreX, coreY, startGuarantee);
            _pendingThemes.TryGetValue(pid, out ITerrainVisualTheme pendingTheme);
            ctx = new PlanetRuntimeContext(data, pendingTheme);
            _contexts[pid] = ctx;
            return ctx;
        }

        public static void SetActivePlanet(string planetId)
        {
            if (!string.IsNullOrEmpty(planetId))
            {
                ActivePlanetId = planetId;
            }
        }

        public static void InvalidateAll()
        {
            TerrainV6Config.BumpRevision();
            foreach (var kv in _contexts)
            {
                CompiledPlanetGenData fresh = TerrainV6Config.LoadOrBuildDefault(
                    kv.Key,
                    kv.Value.PlanetData.Config.WorldSeed,
                    kv.Value.PlanetData.Config.CoreX,
                    kv.Value.PlanetData.Config.CoreY,
                    kv.Value.PlanetData.Config.StartGuaranteeEnabled != 0);
                kv.Value.Rebuild(fresh);
            }
            Log.Info($"[PlanetRuntimeRegistry] Invalidated all planet contexts (Revision={TerrainV6Config.Revision}).");
        }

        public static void DisposeAll()
        {
            foreach (var kv in _contexts)
            {
                kv.Value.Dispose();
            }
            _contexts.Clear();
        }
    }
}
