#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.Collections.Generic;
using BinGames.Sim.Combat;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Emergence;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Stage;
using GameLogic.Terrain;
using GameLogic.View;
using UnityEngine;

namespace GameLogic.GM
{
    /// <summary>
    /// GM 指令集 — 建筑瞬建/补建/清堵、地球生态与地标飞跃、迷雾、天气、昼夜、静默夜、水体画质与 PCG 镜头契约 C 控制。
    /// </summary>
    public static partial class GmCommands
    {
        // ── 建筑补建、全虚影瞬建与清场 ────────────────────────────────────────────

        public static bool QuickPlaceBuildingNearCore(string typeId, out string buildingId)
        {
            buildingId = null;
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(typeId))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            bool prevCreative = GmSessionService.FreeCreativeOverride;
            GmSessionService.SetFreeCreative(true);
            try
            {
                Vector2 origin = WorldView.ObservedSiteId == HomeValleyLayout.RegionId
                    ? CurrentFocusWorldXZ(s)
                    : SignalUplinkService.CorePosition(s);
                GridCell center = GridCell.FromWorld(origin);
                for (int r = 0; r <= 36; r++)
                {
                    for (int dy = -r; dy <= r; dy++)
                    {
                        for (int dx = -r; dx <= r; dx++)
                        {
                            if (Math.Abs(dx) != r && Math.Abs(dy) != r)
                            {
                                continue;
                            }
                            var cell = new GridCell(center.X + dx, center.Y + dy);
                            GridOpResult res = HomeGridService.TryPlace(s, typeId, cell, 0);
                            if (res.Outcome == GridOpResult.Kind.Placed && !string.IsNullOrEmpty(res.BuildingId))
                            {
                                CreativeModeService.CompleteBuildingInstantly(s, res.BuildingId);
                                buildingId = res.BuildingId;
                                HomeValleyPowerGrid.Recompute(s);
                                GmSessionService.MarkDone($"已在 ({cell.X}, {cell.Y}) 补建并瞬间竣工【{HomeGridService.DisplayName(typeId)}】！");
                                return true;
                            }
                        }
                    }
                }
            }
            finally
            {
                if (!prevCreative)
                {
                    GmSessionService.SetFreeCreative(false);
                }
            }
            GmSessionService.SetFeedback($"附近 36 格内未找到可放置【{HomeGridService.DisplayName(typeId)}】的合法平地，请移到空旷处重试。");
            return false;
        }

        public static bool CompleteAllPendingConstruction()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            bool prev = GmSessionService.FreeCreativeOverride;
            GmSessionService.SetFreeCreative(true);
            int done;
            try
            {
                done = CreativeModeService.CompleteAllPendingGhosts(s);
            }
            finally
            {
                if (!prev)
                {
                    GmSessionService.SetFreeCreative(false);
                }
            }
            HomeValleyPowerGrid.Recompute(s);
            GmSessionService.MarkDone(done > 0
                ? $"已瞬间竣工全部 {done} 项在建建筑/传送带/管线/顶棚虚影！"
                : "当前没有等待施工的虚影。");
            return true;
        }

        public static bool ClearAllLeaksAndSiteDebris()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int leaks = s.Pipes?.Leaks?.Length ?? 0;
            if (s.Pipes != null)
            {
                s.Pipes.Leaks = Array.Empty<PipeLeakRecord>();
            }
            CombatSite homeSite = CombatSites.Get(HomeValleyLayout.RegionId);
            if (homeSite != null && !homeSite.IsDisposed)
            {
                for (int i = 1; i <= leaks + 32; i++)
                {
                    homeSite.Kernel.RemoveLeakZone(i);
                }
            }
            PipeLeakService.ResetSessionState();

            int debrisCleared = 0;
            Vector2 focus = CurrentFocusWorldXZ(s);
            GridCell c = GridCell.FromWorld(focus);
            var items = new List<EmgPersistItem>(32);
            SitePersistService.CollectInBox(s, new GridCell(c.X - 60, c.Y - 60), new GridCell(c.X + 60, c.Y + 60), items);
            for (int i = 0; i < items.Count; i++)
            {
                string tid = SitePersistService.TargetOf(items[i].Kind, items[i].Id);
                if (SitePersistService.TryClearTarget(s, tid))
                {
                    debrisCleared++;
                }
            }
            GmSessionService.MarkDone($"已清除全部 {leaks} 处流体泄漏液洼，以及镜头附近 {debrisCleared} 处场地残骸与阻塞物。");
            return true;
        }

        // ── PCG 地形生态/地标飞跃与迷雾 ──────────────────────────────────────────

        public static bool RevealAllFogOfWar()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            Vector2 core = SignalUplinkService.CorePosition(s);
            HomeGridService.RevealArea(s, core, 3200f);
            HomeExplorationService.OnAreaRevealed(s, Mathf.RoundToInt(core.x), Mathf.RoundToInt(core.y), 3200);
            GmSessionService.MarkDone("已驱散整个地球表面战争迷雾，战略地图与地表全览可见！");
            return true;
        }

        /// <summary>一键飞跃地球各生态群系或英雄地标（可选同步把选中机体瞬移过去）。</summary>
        public static bool TeleportToEarthLocation(string targetKey, bool bringSelectedMachine)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(targetKey))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            if (WorldView.ObservedSiteId != HomeValleyLayout.RegionId)
            {
                EnterSite(HomeValleyLayout.RegionId);
            }

            Vector2 dest;
            string label;
            if (!TryResolveEarthTarget(s, targetKey, out dest, out label))
            {
                GmSessionService.SetFeedback($"当前世界种子未生成目标地貌【{targetKey}】。");
                return false;
            }

            HomeGridService.RevealArea(s, dest, 96f);
            WorldView.FlyTo(HomeValleyLayout.RegionId, dest);

            if (bringSelectedMachine)
            {
                int? sel = GameRoot.HomeValley?.SelectedMachineLogicId;
                if (sel.HasValue)
                {
                    CombatSite site = CombatSites.Get(HomeValleyLayout.RegionId);
                    if (site != null && site.TryGetMachineUnit(sel.Value, out int unitId))
                    {
                        site.SetUnitPosition(unitId, dest);
                    }
                    if (MachineRegistry.TryGetRecord(sel.Value, out MachineRecord rec) && rec != null)
                    {
                        rec.WorldPosition = dest;
                    }
                }
            }

            GmSessionService.MarkDone($"镜头已飞往【{label}】({dest.x:0}, {dest.y:0})，并已驱散周边迷雾。");
            return true;
        }

        private static bool TryResolveEarthTarget(CampaignState s, string key, out Vector2 pos, out string label)
        {
            pos = SignalUplinkService.CorePosition(s);
            label = "归还谷地";
            if (key == "return_valley")
            {
                return true;
            }

            // 1. 优先查世界规划层的 5 大领地（静默/铸造/澄净/超频/白潮）
            WorldPlan plan = WorldGenService.PlanFor(s);
            if (plan != null)
            {
                for (int i = 0; i < plan.Territories.Count; i++)
                {
                    PlannedTerritory t = plan.Territories[i];
                    if (t != null && string.Equals(t.Id, key, StringComparison.Ordinal))
                    {
                        if (key == "white_tide")
                        {
                            var wtCtx = TerrainV6CampaignBridge.GetOrCreateCampaignContext(s);
                            wtCtx?.ActivateWhiteTideBeachhead();
                        }
                        pos = new Vector2(t.CenterX, t.CenterY);
                        label = Localization.GameText.Get(t.NameKey);
                        return true;
                    }
                }
            }

            // 2. 查 GenV6 宏观规划中的生态区与英雄地标
            PlanetRuntimeContext ctx = TerrainV6CampaignBridge.GetOrCreateCampaignContext(s);
            TerrainV6MacroPlan v6Plan = ctx?.Source?.Plan;
            if (v6Plan != null && v6Plan.IsCreated)
            {
                if (key == "biome_ocean")
                {
                    return TryFindZoneByBiome(v6Plan, 7, "外海陆架与沙滩", out pos, out label);
                }
                if (key == "biome_wasteland")
                {
                    return TryFindZoneByBiome(v6Plan, 6, "荒原外延带", out pos, out label);
                }
                if (key == "biome_jungle")
                {
                    return TryFindZoneByBiome(v6Plan, 8, "自然丛林生态斑块", out pos, out label);
                }
                if (key == "biome_valley")
                {
                    return TryFindZoneByBiome(v6Plan, 9, "温带河谷草原斑块", out pos, out label);
                }
                if (key == "lm_bridge")
                {
                    return TryFindLandmark(v6Plan, LandmarkCategoryV6.StoneArchBridge, "石拱桥地标", out pos, out label);
                }
                if (key == "lm_town")
                {
                    return TryFindLandmark(v6Plan, LandmarkCategoryV6.RuinTownCenter, "废墟城镇中心", out pos, out label);
                }
                if (key == "lm_viaduct")
                {
                    return TryFindLandmark(v6Plan, LandmarkCategoryV6.UrbanViaduct, "城市高架桥", out pos, out label);
                }
                if (key == "lm_crane")
                {
                    return TryFindLandmark(v6Plan, LandmarkCategoryV6.UrbanGantryCrane, "工业龙门吊", out pos, out label);
                }
            }
            return false;
        }

        private static bool TryFindZoneByBiome(TerrainV6MacroPlan plan, byte biomeId, string name, out Vector2 pos, out string label)
        {
            pos = Vector2.zero;
            label = name;
            for (int i = 0; i < plan.Zones.Length; i++)
            {
                MacroZoneV6 z = plan.Zones[i];
                if (z.BiomeId == biomeId)
                {
                    pos = new Vector2(z.Ax, z.Ay);
                    return true;
                }
            }
            return false;
        }

        private static bool TryFindLandmark(TerrainV6MacroPlan plan, byte category, string name, out Vector2 pos, out string label)
        {
            pos = Vector2.zero;
            label = name;
            for (int i = 0; i < plan.Landmarks.Length; i++)
            {
                PlannedLandmarkSlot slot = plan.Landmarks[i];
                if (slot.Category == category)
                {
                    pos = new Vector2(slot.OriginX, slot.OriginY);
                    return true;
                }
            }
            return false;
        }

        // ── 天气、昼夜时间、静默夜、水体画质、PCG 缩放/显隐（契约 C）─────────────

        public static bool SetWeatherNow(string weatherKind)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            WeatherFrontState fs = WeatherService.StateOf(s);
            if (string.IsNullOrEmpty(weatherKind) || weatherKind == "clear")
            {
                if (fs != null)
                {
                    fs.ActiveKind = string.Empty;
                    fs.ActiveSerial = 0;
                    fs.Fronts = Array.Empty<WeatherFrontRecord>();
                }
                WeatherView.Apply(string.Empty, 0f);
                GmSessionService.MarkDone("已切换当前天气为【晴朗】。");
                return true;
            }
            if (fs != null)
            {
                fs.Fronts = Array.Empty<WeatherFrontRecord>();
                fs.ActiveKind = string.Empty;
                fs.ActiveSerial = 0;
            }
            WeatherService.ScheduleForTests(s, weatherKind, 0.0, 600.0);
            WeatherService.WorldStep(s, GameClock.Ticks);
            WeatherView.Tick(true);
            GmSessionService.MarkDone($"已切换当前天气为【{WeatherService.NameOf(weatherKind)}】（持续 10 分钟游戏时间）。");
            return true;
        }

        public static bool SetTimeOfDayHour(float targetHour)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            double clamped = Mathf.Clamp(targetHour, 0f, 23.95f);
            double curHour = GameClock.HourOfDay(GameClock.GameSeconds);
            double deltaHours = clamped - curHour;
            if (deltaHours <= 0.01)
            {
                deltaHours += 24.0; // 单调时钟只前进不倒退，保证所有计时器零异常
            }
            long deltaTicks = GameClock.TicksFor(deltaHours * GameClock.HourSeconds);
            GameClock.SkipForTests(s, deltaTicks);
            DayNightLighting.Tick(true);
            GmSessionService.MarkDone($"已将游戏时刻拨至 {GameClock.FormatDayTime(GameClock.GameSeconds)}。");
            return true;
        }

        public static bool AdvanceGameHours(double hours)
        {
            if (!TryState(out CampaignState s) || hours <= 0.0)
            {
                return false;
            }
            GmSessionService.BeginMutation();
            long ticks = GameClock.TicksFor(hours * GameClock.HourSeconds);
            GameClock.SkipForTests(s, ticks);
            DayNightLighting.Tick(true);
            GmSessionService.MarkDone($"已推进游戏时间 +{hours:0.#} 小时 → 当前 {GameClock.FormatDayTime(GameClock.GameSeconds)}。");
            return true;
        }

        public static bool SetSilentNightNow(bool start)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            SilentNightState sn = SilentNightService.StateOf(s);
            if (start)
            {
                SilentNightService.ScheduleForTests(s, 0.0, 180.0, raid: false);
                SilentNightService.WorldStep(s, GameClock.Ticks);
                DayNightLighting.Tick(true);
                GmSessionService.MarkDone("已立即开启【静默夜】（持续 3 分钟游戏时间）。");
                return true;
            }
            if (sn != null)
            {
                sn.Active = false;
                sn.EndTick = GameClock.Ticks;
            }
            SilentNightService.WorldStep(s, GameClock.Ticks);
            DayNightLighting.Tick(true);
            GmSessionService.MarkDone("已提前结束当前静默夜，恢复正常照明与信号通讯。");
            return true;
        }

        private static bool IsObservedPlanetSurface(out string blockedMessage)
        {
            IWorldSite observed = WorldView.ObservedSite;
            if (observed == null || observed.SurfaceKind != WorldSurfaceKind.Planet)
            {
                blockedMessage = "当前位于远征或室内场景，地球地形、水体与星球视角控制仅在【归还谷地（地球表面）】生效，请先切回归还谷地。";
                return false;
            }
            blockedMessage = null;
            return true;
        }

        public static bool SetWaterStyleMode(WaterStyleMode mode, string displayName)
        {
            if (!IsObservedPlanetSurface(out string blocked))
            {
                GmSessionService.SetFeedback(blocked);
                return false;
            }
            TerrainWaterProfile profile = TerrainWaterProfile.ActiveProfile;
            if (profile == null)
            {
                GmSessionService.SetFeedback("当前水体配置尚未加载（请先进入地球表面场景）。");
                return false;
            }
            profile.ApplyPreset(mode);
            profile.EnableLiveOverride = true;
            profile.ApplyLiveShaderGlobals();
            GmSessionService.MarkDone($"已将地球水体渲染切换为【{displayName}】并实时推送全局着色器参数。");
            return true;
        }

        public static bool SetCameraAltitudePreset(float aglMeters, float? pitchDeg, string label)
        {
            if (!IsObservedPlanetSurface(out string blocked))
            {
                GmSessionService.SetFeedback(blocked);
                return false;
            }
            if (!WorldView.Director.IsBound)
            {
                GmSessionService.SetFeedback("当前镜头尚未绑定到游戏场景。");
                return false;
            }
            WorldView.SetCameraAltitudePresetForGm(aglMeters, pitchDeg);
            GmSessionService.MarkDone($"已将主相机切换至【{label}】（高度 {aglMeters:0} 米）。");
            return true;
        }

        public static bool SetViewRadiusChunks(int? chunks)
        {
            if (!IsObservedPlanetSurface(out string blocked))
            {
                GmSessionService.SetFeedback(blocked);
                return false;
            }
            GmSessionService.ViewRadiusOverride = chunks;
            WorldPlanetView.SetViewRadiusChunksOverride(chunks);
            GmSessionService.MarkDone(chunks.HasValue
                ? $"已将地表视野区块半径设为 {chunks.Value} 圈。"
                : "已恢复地表默认视野区块半径。");
            return true;
        }

        public static bool SetTerrainWhitebox(bool whitebox)
        {
            if (!IsObservedPlanetSurface(out string blocked))
            {
                GmSessionService.SetFeedback(blocked);
                return false;
            }
            GmSessionService.WhiteboxTerrain = whitebox;
            WorldPlanetView.SetVisualModeForGm(whitebox);
            GmSessionService.MarkDone(whitebox
                ? "已切换地形为【白盒对比模式】。"
                : "已切换地形回【正式高清贴图模式】。");
            return true;
        }

        public static bool SetFeatureVisibility(bool? grass, bool? waterInteract, bool? ecoProps, bool? windFx, bool? roofs)
        {
            if (!IsObservedPlanetSurface(out string blocked))
            {
                GmSessionService.SetFeedback(blocked);
                return false;
            }
            if (grass.HasValue) GmSessionService.GrassVisible = grass.Value;
            if (waterInteract.HasValue) GmSessionService.WaterInteractVisible = waterInteract.Value;
            if (ecoProps.HasValue) GmSessionService.EcoPropsVisible = ecoProps.Value;
            if (windFx.HasValue) GmSessionService.WindFxVisible = windFx.Value;
            if (roofs.HasValue) GmSessionService.RoofsVisible = roofs.Value;
            // 纯内存覆盖，经 WorldPlanetView.GmRoofsVisibilityOverride 由 RoofView 消费，绝不改写 CampaignState 存档
            WorldPlanetView.SetFeatureVisibilityOverride(grass, waterInteract, ecoProps, windFx, roofs);
            GmSessionService.MarkDone("已实时更新 PCG 场景元素显隐状态。");
            return true;
        }

        public static bool SetStrategicOverlay(OverlayKind kind, string label)
        {
            OverlayService.Set(kind);
            GmSessionService.MarkDone(kind == OverlayKind.None
                ? "已关闭所有战术数据叠加层。"
                : $"已开启数据叠加层：【{label}】。");
            return true;
        }
    }
}
#endif
