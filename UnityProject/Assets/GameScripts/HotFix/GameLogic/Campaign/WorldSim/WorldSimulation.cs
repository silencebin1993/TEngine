using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Campaign.Nav;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Core;
using TEngine;
using UnityEngine;

namespace GameLogic.Campaign.WorldSim
{
    /// <summary>
    /// FG0-ARCH-01（FG14 FGR-ARC-002 整个世界同时运行、FGR-ARC-009 统一时钟；FG00 FGR-BASE-021 观察不改变结果）：同一个世界模拟。
    ///
    /// Demo 的家园、破碎都市、铸造前哨三个区域控制器不再互斥：它们是同一个世界里的三个地点（<see cref="IWorldSite"/>），
    /// 已载入的地点**全部同时**按统一时钟（<see cref="GameClock"/>）的固定步推进，外加星球上行进中的队伍（<see cref="WorldTransitSystem"/>）。
    /// 镜头（<see cref="WorldView"/>）只决定玩家看哪里、输入给谁，**不决定谁在运行**。
    ///
    /// 每帧：全局输入与镜头 → 统一时钟给出本帧步数 → 逐步推进全部地点与队伍（固定顺序：家园、破碎都市、铸造前哨、队伍）→
    /// 被观察的地点处理玩家输入与画面对账 → 星球表现层（流式加载、地貌、队伍标记）。
    /// 热更层每帧开销 = O(地点数 × 步数) 次调度；地点内部的逐机器逻辑是 Demo 遗留（机器数个位～十位），
    /// 后期规模的逐单位 / 逐弹体逻辑在 FG0-ARCH-03 下沉内核（DEBT-FG0ARCH01-03）。
    ///
    /// 生命周期：新建 / 读档接到战役时（没有任何已载入地点）重置会话态（新的控制器实例、各系统的会话静态量、时钟从存档恢复）；
    /// 回主菜单 / 回滚时 <see cref="UnloadAll"/>。派遣远征只载入远征地点，**不退出家园**。
    /// </summary>
    public static class WorldSimulation
    {
        public static HomeValleyController Home { get; private set; }
        public static FracturedCityController FracturedCity { get; private set; }
        public static FoundryOutpostController FoundryOutpost { get; private set; }

        /// <summary>FG8-GEN-02（FGR-GEN-042）：已载入的室内场地（表面 ID → 地点；有机器在里面才载入，全部离开 / 全灭后卸载）。</summary>
        private static readonly SortedDictionary<string, InteriorSiteController> Interiors = new SortedDictionary<string, InteriorSiteController>(StringComparer.Ordinal);
        private static readonly List<InteriorSiteController> InteriorScratch = new List<InteriorSiteController>(2);

        public static InteriorSiteController Interior(string surfaceId) =>
            surfaceId != null && Interiors.TryGetValue(surfaceId, out InteriorSiteController c) ? c : null;

        public static IEnumerable<InteriorSiteController> LoadedInteriors
        {
            get
            {
                foreach (InteriorSiteController c in Interiors.Values)
                {
                    if (c != null && c.IsLoaded)
                    {
                        yield return c;
                    }
                }
            }
        }

        /// <summary>把机器转进室内场地（没载入就载入；读档恢复时 <paramref name="resume"/> = true，从战斗快照恢复）。家园继续运行。</summary>
        public static InteriorSiteController LoadInterior(string surfaceId, IEnumerable<int> logicIds, bool resume)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || !InteriorSiteService.IsInteriorSurface(surfaceId))
            {
                return null;
            }
            EnsureSession(state);
            if (!Interiors.TryGetValue(surfaceId, out InteriorSiteController site) || site == null)
            {
                site = new InteriorSiteController(surfaceId);
                Interiors[surfaceId] = site;
            }
            RunAsSite(site.SiteId, () => site.Enter(logicIds, resume)); // FG15-UX-02（FG-GAP-117）：载入 / 读档对账时发出的通知记到这个地点，不取镜头所在处
            BindLivePositions();
            return site;
        }

        /// <summary>卸载室内场地（里面没有机器了 / 世界卸载）。</summary>
        public static void UnloadInterior(string surfaceId, bool dropRecord)
        {
            if (Interiors.TryGetValue(surfaceId ?? string.Empty, out InteriorSiteController site) && site != null)
            {
                site.Exit(dropRecord);
                Interiors.Remove(surfaceId);
            }
        }

        /// <summary>正在执行模拟步的地点 ID（只在某个地点的 SimStep 期间非空）——通知与反馈时刻据此记下“发生在哪个地点”。</summary>
        public static string CurrentSiteId { get; private set; }

        /// <summary>FG1-SIG-07：在模拟步里、但不在某个地点的 SimStep 之内（覆盖评估在步首统一做）时，把通知 / 反馈记到事件真正发生的地点。
        /// 执行完恢复原值；可嵌套。</summary>
        public static void RunAsSite(string siteId, Action action)
        {
            if (action == null)
            {
                return;
            }
            string prev = CurrentSiteId;
            CurrentSiteId = siteId;
            try
            {
                action();
            }
            finally
            {
                CurrentSiteId = prev;
            }
        }

        /// <summary>本会话执行过的模拟步数、单步耗时（性能证据）。</summary>
        public static long StepsExecuted { get; private set; }
        public static double LastStepMs { get; private set; }
        public static double MaxStepMs { get; private set; }
        public static double LastFrameSimMs { get; private set; }
        public static int SessionResetCount { get; private set; }

        private static readonly List<IWorldSite> SitesScratch = new List<IWorldSite>(3);
        private static readonly HashSet<long> ActiveChunkSet = new HashSet<long>();
        private static readonly Stopwatch StepWatch = new Stopwatch();
        private static double _objectiveTimer;
        private static double _activityTimer;

        /// <summary>活跃区块（有己方实体 / 行进中的队伍 / 被观察）数量与查询（FGR-GEN-052 第 1、2 条；回收规则据此保留）。</summary>
        public static int ActiveChunkCount => ActiveChunkSet.Count;
        public static bool IsChunkActive(long key) => ActiveChunkSet.Contains(key);
        public static int ActivityRefreshCount { get; private set; }

        /// <summary>已载入的地点（固定顺序：家园、破碎都市、铸造前哨）。</summary>
        public static IReadOnlyList<IWorldSite> LoadedSites
        {
            get
            {
                SitesScratch.Clear();
                if (Home != null && Home.IsLoaded)
                {
                    SitesScratch.Add(Home);
                }
                if (FracturedCity != null && FracturedCity.IsLoaded)
                {
                    SitesScratch.Add(FracturedCity);
                }
                if (FoundryOutpost != null && FoundryOutpost.IsLoaded)
                {
                    SitesScratch.Add(FoundryOutpost);
                }
                foreach (InteriorSiteController c in Interiors.Values)
                {
                    if (c != null && c.IsLoaded)
                    {
                        SitesScratch.Add(c);
                    }
                }
                return SitesScratch;
            }
        }

        public static bool AnyLoaded =>
            (Home != null && Home.IsLoaded) || (FracturedCity != null && FracturedCity.IsLoaded) || (FoundryOutpost != null && FoundryOutpost.IsLoaded)
            || AnyInteriorLoaded();

        private static bool AnyInteriorLoaded()
        {
            foreach (InteriorSiteController c in Interiors.Values)
            {
                if (c != null && c.IsLoaded)
                {
                    return true;
                }
            }
            return false;
        }

        public static IWorldSite FindSite(string siteId)
        {
            if (string.IsNullOrEmpty(siteId))
            {
                return null;
            }
            if (siteId == HomeValleyLayout.RegionId)
            {
                return Home;
            }
            if (siteId == FracturedCityLayout.RegionId)
            {
                return FracturedCity;
            }
            if (siteId == FoundryOutpostLayout.RegionId)
            {
                return FoundryOutpost;
            }
            return Interior(siteId);
        }

        public static bool IsSiteLoaded(string siteId) => FindSite(siteId)?.IsLoaded ?? false;

        /// <summary>当前在外的远征地点（没有返回 null）。</summary>
        public static IWorldSite ActiveExpedition =>
            FracturedCity != null && FracturedCity.IsLoaded ? FracturedCity :
            FoundryOutpost != null && FoundryOutpost.IsLoaded ? (IWorldSite)FoundryOutpost : null;

        // ── 载入 / 卸载 ─────────────────────────────────────────────────────────

        /// <summary>接入一个战役：没有任何已载入地点时重置会话态（控制器用新实例、各系统会话静态量清零、时钟从存档恢复）。</summary>
        private static void EnsureSession(CampaignState state)
        {
            if (AnyLoaded)
            {
                return;
            }
            ResetSessionState();
            GameClock.Bind(state);
            Logistics.PipeLeakService.RestoreAreaHits(state); // FG15-SYS-01（P19）：读档前已取走、还没对账的斑块蚀设施伤害接着结算
            SessionResetCount++;
        }

        /// <summary>重置本会话的运行时状态（不动存档数据）：Demo 服务里的静态计时 / 看门狗 / 去重集合也在这里清零，
        /// 否则上一次载入残留的计时会让同一存档读两次跑出不同结果。</summary>
        public static void ResetSessionState()
        {
            BinGames.Sim.ViewOrigin.Reset(); // FG15-SYS-02：新战役 / 读档前画面原点回 0（DEBT-FG0ARCH01-02）
            HomeValleyWorkOrders.ResetSessionState();
            Economy.HomeInventory.ResetSessionState(); // FG4-ECO-01：物资索引按新战役重建
            Economy.ItemFlowStats.ResetSessionState();
            Economy.ProductionStats.ResetSessionState(); // FG4-ECO-08：统计的会话计数（存档里的桶不动）
            Economy.ItemDistribution.Invalidate();
            HomeValleySoftlockGuard.ResetSessionState();
            Economy.SoftlockService.ResetSessionState(); // FG4-ECO-10
            Economy.ResearchService.ResetSessionState(); // FG5-RND-01：实验室索引、效果缓存、阵营分支缓存按新战役重建
            Economy.TestRangeService.ResetSessionState(); // FG5-RND-03：仿真投影是运行时状态（不存档），换战役 / 读档时清掉
            Economy.FusionService.ResetSessionState();
            Economy.LootPickService.ResetSessionState(); // FG8-LOOT-02：数据包的会话统计与“可以分拣了”提示去重（存档里的数据包不动）
            Economy.CargoService.ResetSessionState(); // FG8-LOOT-03：货舱的会话统计（存档里的货舱记录不动）
            Economy.GroundLootExpiry.ResetSessionState(); // FG8-EXP-05：地上战利品到期的缓存（最近的到期步）随世界重置
            Economy.BlackBoxService.ResetSessionState(); // FG5-RND-06：陈列馆索引、“第一座陈列馆建成”钩子标记按新会话重来
            Economy.IntelService.ResetSessionState(); // FG5-RND-05：监听站索引、“第一座监听站建成”钩子标记按新会话重来 // FG5-RND-04：界面反馈与“第一座合成台建成”钩子标记按新会话重来；绑定刻录台的熔合接口
            Defense.TurretService.ResetSessionState(); // FG6-DEF-01：炮塔的运行时缓存（编译结果、补给原因）按新会话重建；存档里的炮塔记录不动
            OwnOutpostService.ResetSessionState(); // FG8-OUT-01：前哨站的运行时索引（聚合群 → 记录）按新会话重建；存档里的前哨站记录不动
            Regions.DropPodService.ResetSessionState(); // FG8-DROP-01：投送舱的运行时缓存（下一个事件步、首次钩子）按新会话重建；存档里的站与舱不动
            Defense.RepairDroneService.ResetSessionState(); // FG6-DEF-03：维修无人机的运行时缓存（候选目标、占用、首次钩子）按新会话重建
            Defense.DefenseService.ResetSessionState(); // FG6-DEF-02：防御建筑的运行时缓存（耐久推送、缺流体原因、护盾 / 陷阱清单）按新会话重建
            Defense.RaidDirectorService.ResetSessionState(); // FG6-DEF-04：突袭导演的会话统计清零（存档里的计划与计时不动）
            Defense.RaidResultService.ResetSessionState(); // FG6-DEF-08：突袭结算的会话统计与待执行的预警自动存档清零（存档里的结算记录不动）
            Env.VibrationService.ResetSessionState(); // FG12-EVT-02：减震基座索引、爆炸阈值下发对象按新会话重建；存档里的震动值与蠕虫不动
            Env.WormEventService.ResetSessionState();
            Env.DecoyTerminalService.ResetSessionState(); // FG12-EVT-05：会话读数清零（识别 / 触发 / 伏击记录随存档）
            Env.OrbitalDropService.ResetSessionState(); // FG12-EVT-04：会话读数清零（落点与倒计时在事件导演的实例记录里，随存档）
            Env.CaravanService.ResetSessionState(); // FG12-EVT-06：会话读数清零（商品与剩余库存在事件导演域里，随存档）
            Defense.SiegeService.ResetSessionState(); // FG6-DEF-05：攻城的运行时缓存（耐久推送、首次钩子、统计）按新会话重建；存档里的剧场与队伍不动
            Logistics.PipeLeakService.ResetSessionState(); // FG6-LOG-10：液洼的运行时索引与统计按新会话重建；存档里的液洼记录不动（第一次有家园战斗地点时与内核对账）
            HomeValleyAlarms.ResetSessionState();
            HomeValleyCombatTargets.ResetSessionState();
            HomeValleyFactory.ResetSessionState(); // FG4-ECO-03：装配站等料指纹与输入口堵塞提示按新会话重算
            WorldOutpostSystem.ResetSession();
            TerritoryControlService.ResetSession(); // FG8-EXP-03：领地控制的会话统计与缓存（存档里的领地记录不动）
            NavService.ResetCounters();
            ActiveChunkSet.Clear();
            _objectiveTimer = 0;
            _activityTimer = 0;
            StepsExecuted = 0;
            MaxStepMs = 0;
            LastStepMs = 0;
            _inStep = false;
            AfterStepActions.Clear();
            Regions.BaptismTowerBoss.ResetSessionState(); // FG10-BOSS-01：排到步末的开战回调随队列清掉，排队标记跟着清
#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
            GM.GmSessionService.ResetSession();
#endif
        }

        public static HomeValleyController LoadHome(bool resume)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                Log.Error("[WorldSimulation] 没有活动战役，拒绝载入家园。");
                return Home;
            }
            if (Home != null && Home.IsLoaded)
            {
                return Home;
            }
            EnsureSession(state);
            // FG0-ARCH-06：星球表面的寻路内核先于家园建好（家园的战斗内核打开时绑定它的通行镜像；读档时恢复排队的请求与待采纳的结果）。
            NavService.Bind(state);
            Home = new HomeValleyController();
            string prevSite = CurrentSiteId;
            CurrentSiteId = HomeValleyLayout.RegionId; // FG15-UX-02（FG-GAP-117）：开局搭场景 / 读档对账（装配站停机等）的通知显式记到家园
            try
            {
            Home.Enter(resume);
            // FG6-DEF-04 修复（DEBT-FG3GEN01-05 的出发地前提）：新战役 / 旧档第一次进家园时把家园区侦察巢登记成据点（幂等，按种子）。
            // 原来只在 InitializeNewGrid 里登记，但寻路服务先建格网（NavService.Bind → MapFor）走了旧档迁移分支、把布局版本写掉了，
            // InitializeNewGrid 提前返回——主菜单新建的 v2 战役一个侦察巢都没有，突袭只能从迷雾外来。v0 / v1 世界没有点位分布，什么也不做。
            WorldGen.WorldGenService.SeedHomeZoneOutposts(state);
            WorldGen.WorldGenService.SeedTerritoryOutposts(state); // FG8-GEN-02：阵营领地据点与零散前哨（v3 世界；幂等）
            Regions.SiteGarrisonService.SeedAll(state); // FG9-ACT1-01：两个远征地点里的领地驻军据点（v3 世界；幂等，旧档第一次载入时补登记）
            NavService.AfterSitesLoaded(state);
            if (Home.IsLoaded)
            {
                BindLivePositions();
                HomeGridService.Streamer(state).KeepResident = IsChunkActive;
                // FG0-ARCH-02：星球表面的传送带内核随家园载入（从存档恢复），与家园同一生命周期。
                BeltNetworkService.Load(state);
                PipeNetworkService.Load(state);
                // FG4-ECO-02：生产建筑的运行时索引随家园载入（下一次对账按存档里的句柄核对管线内核）。
                Economy.ProductionService.OnLoad(state);
                RefreshActivity(state);
            }
            }
            finally
            {
                CurrentSiteId = prevSite;
            }
            return Home;
        }

        /// <summary>派遣（或读档恢复）到破碎都市：只载入远征地点，家园继续运行。</summary>
        public static FracturedCityController LoadFracturedCity(IEnumerable<int> expeditionLogicIds, bool resume)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return FracturedCity;
            }
            if (FracturedCity != null && FracturedCity.IsLoaded)
            {
                return FracturedCity;
            }
            EnsureSession(state);
            FracturedCity = new FracturedCityController();
            RunAsSite(FracturedCity.SiteId, () => FracturedCity.Enter(expeditionLogicIds, resume)); // FG15-UX-02（FG-GAP-117）
            BindLivePositions();
            return FracturedCity;
        }

        public static FoundryOutpostController LoadFoundryOutpost(IEnumerable<int> expeditionLogicIds, bool resume)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return FoundryOutpost;
            }
            if (FoundryOutpost != null && FoundryOutpost.IsLoaded)
            {
                return FoundryOutpost;
            }
            EnsureSession(state);
            FoundryOutpost = new FoundryOutpostController();
            RunAsSite(FoundryOutpost.SiteId, () => FoundryOutpost.Enter(expeditionLogicIds, resume)); // FG15-UX-02（FG-GAP-117）
            BindLivePositions();
            return FoundryOutpost;
        }

        /// <summary>全部卸载（回主菜单 / 回滚 / 自检之间）。卸载顺序：远征地点先（撤离数据按“暂离”处理，不结算），家园最后。</summary>
        public static void UnloadAll()
        {
            FracturedCity?.Exit(evacuateSuccess: false);
            FoundryOutpost?.Exit(evacuateSuccess: false);
            // FG8-GEN-02：室内场地按“暂离”卸载（战斗快照保留在存档里，读档后从快照恢复）。
            InteriorScratch.Clear();
            InteriorScratch.AddRange(Interiors.Values);
            foreach (InteriorSiteController c in InteriorScratch)
            {
                c?.Exit(dropRecord: false);
            }
            Interiors.Clear();
            InteriorScratch.Clear();
            InteriorSiteService.ResetSession();
            Economy.TestRangeService.ResetSessionState(); // FG5-RND-03：靶场的仿真地点随世界卸载释放（投影不存档，不记结果）。
            Home?.Exit();
            BeltNetworkService.Unload();
            PipeNetworkService.Unload();
            Economy.ProductionService.OnUnload();
            HomeValleyPowerGrid.Unbind(); // FG3-LOG-06：电网内核随世界卸载（先把曲线与储能写回绑定的战役）。
            Combat.CombatSites.CloseAll(); // FG0-ARCH-03：保险——各地点 Exit 已各自释放内核，这里确保没有泄漏的原生容器。
            NavService.Unload(); // FG0-ARCH-06：寻路内核在战斗内核之后释放（战斗内核绑定着它的通行镜像）。
            Signal.SignalLinkService.ClearWatch(); // FG1-SIG-04：链路预警是运行时状态，随世界卸载清掉。
            Signal.SignalUplinkService.OnWorldUnloaded(); // FG1-SIG-07 审查修复：接入 / 跳回家园的过渡是运行时状态，不带进下一局或读档后的对局。
            Signal.SignalCoverageService.Clear(); // 覆盖源缓存引用着旧战役：一并清掉。
            GameLogic.View.SignalLinkView.Clear(); // 地图预警圈用共享材质：先于材质释放。
            GameLogic.View.SignalCoverageOverlayView.Clear(); // FG1-SIG-07：覆盖网络叠加层同样用共享材质。
            GameLogic.View.PowerCoverageOverlayView.Clear(); // FG3-LOG-06：电力覆盖叠加层同样用共享材质。
            GameLogic.View.MachineMorphView.Clear(); // FG1-VFX-01：形变部件的共享网格与材质随世界成对释放（部件已随各地点表现对象销毁）。
            GameLogic.View.ViewMaterials.ReleaseAll(); // FG0-ARCH-03：地点表现对象的共享材质与世界成对释放（各地点的表现对象此时已全部销毁）。
            FracturedCity = null;
            FoundryOutpost = null;
            Home = null;
            MachineRegistry.LivePositionProvider = null;
            WorldView.Reset();
            ActiveChunkSet.Clear();
            CurrentSiteId = null;
        }

        /// <summary>存档前把每个已载入地点的实时状态（机器位置、血量）写回记录——不卸载。</summary>
        public static void SyncAllForSave()
        {
            // FG5-RND-03（FGR-RND-031 / FG05 第 5 章“靶场测试中存档”）：投影不进存档——存档前正在进行的测试直接结束，读数记进测试记录，读档后靶场空闲。
            Economy.TestRangeService.EndAllForSave(CampaignSession.Current);
            foreach (IWorldSite site in LoadedSites.ToArray())
            {
                site.SyncLiveStateForSave();
            }
            // FG0-ARCH-02：传送带内核快照（按网络分块）写进 BeltItemState。
            BeltNetworkService.WriteTo(BeltNetworkService.BoundState);
            PipeNetworkService.WriteTo(PipeNetworkService.BoundState);
            Logistics.PipeLeakService.WriteTo(CampaignSession.Current); // FG15-SYS-01（P19）：在途的斑块蚀设施累计进存档
            // FG3-LOG-06：电网曲线、电网编号锚点与储能存量写进 PowerGridState（拓扑本身读档后按建筑记录重算）。
            HomeValleyPowerGrid.WriteTo(HomeValleyPowerGrid.BoundState);
            // FG6-DEF-01：炮塔在内核里的耐久写回炮塔座建筑（热量 / 补给 / 朝向随内核快照，流体随管线快照）。
            Defense.TurretService.WriteTo(CampaignSession.Current);
            // FG6-DEF-02：防御结构单位的耐久写回建筑、护盾值写回记录（护盾随内核快照，陷阱流体随管线快照）。
            Defense.DefenseService.WriteTo(CampaignSession.Current);
            // FG6-DEF-03：出动中的维修无人机在内核里的耐久写回记录（单位随内核快照）。
            Defense.RepairDroneService.WriteTo(CampaignSession.Current);
            // FG6-DEF-05：攻城期间进了内核的建筑，耐久写回建筑（攻城单位、流场输入随内核快照；流场本身读档后重算）。
            Defense.SiegeService.WriteTo(CampaignSession.Current);
            // FG0-ARCH-03：每个已载入地点的战斗内核快照（单位、编队命令、冷却、热量、标记、飞行中的弹体）写进 CombatState。
            Combat.CombatSites.WriteTo(CampaignSession.Current);
            // FG6-DEF-04：突袭导演在后台长路线通道里还没到采纳步的那条路线，取出来存进计划（读档后在同一采纳步交到）。
            Defense.RaidDirectorService.WriteTo(CampaignSession.Current);
            Env.HeritageService.StashReach(CampaignSession.Current); // FG8-EXP-04：在算的剧情遗产可达校验先取出结果存进存档（读档后在同一采纳步交到）
            // FG0-ARCH-06：寻路内核的排队请求、待采纳结果、还没同步的格网变化写进 NavState（读档接着跑与不存档一致）。
            NavService.WriteTo(CampaignSession.Current);
        }

        private static void BindLivePositions()
        {
            MachineRegistry.LivePositionProvider = LivePosition;
        }

        /// <summary>机器实时位置：问每个已载入的地点（机器只会在一个地点里有表现对象）。</summary>
        public static Vector2? LivePosition(int logicId)
        {
            // 直接查三个地点字段（不用 LoadedSites 的共享缓冲：本方法会在其它遍历过程中被间接调用）。
            // 先按记录所在地点问（刚派遣出去的机器在家园下一步回收标记之前，家园仍留着它的旧标记，不能拿那个位置）。
            if (MachineRegistry.TryGetRecord(logicId, out MachineRecord rec) && rec != null)
            {
                if (rec.RegionId == FracturedCityLayout.RegionId)
                {
                    return FracturedCity != null && FracturedCity.IsLoaded ? FracturedCity.LivePosition(logicId) : null;
                }
                if (rec.RegionId == FoundryOutpostLayout.RegionId)
                {
                    return FoundryOutpost != null && FoundryOutpost.IsLoaded ? FoundryOutpost.LivePosition(logicId) : null;
                }
                if (rec.RegionId == HomeValleyLayout.RegionId)
                {
                    return Home != null && Home.IsLoaded ? Home.LivePosition(logicId) : null;
                }
                if (Interiors.TryGetValue(rec.RegionId ?? string.Empty, out InteriorSiteController inside))
                {
                    return inside != null && inside.IsLoaded ? inside.LivePosition(logicId) : null; // FG8-GEN-02：室内场地
                }
            }
            Vector2? p = Home != null && Home.IsLoaded ? Home.LivePosition(logicId) : null;
            if (!p.HasValue && FracturedCity != null && FracturedCity.IsLoaded)
            {
                p = FracturedCity.LivePosition(logicId);
            }
            if (!p.HasValue && FoundryOutpost != null && FoundryOutpost.IsLoaded)
            {
                p = FoundryOutpost.LivePosition(logicId);
            }
            return p;
        }

        // ── 推进 ────────────────────────────────────────────────────────────────

        /// <summary>每帧（GameRoot.OnUpdate）。<paramref name="tickLimit"/> 只给自检用来精确停在同一步。</summary>
        public static void Frame(float realDt, long tickLimit = long.MaxValue)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || !AnyLoaded)
            {
                return;
            }
            WorldView.FrameBegin(state);
            int steps = GameClock.Advance(realDt, tickLimit);
            double before = StepWatch.Elapsed.TotalMilliseconds;
            for (int i = 0; i < steps; i++)
            {
                StepOnce(state);
                if (!ReferenceEquals(state, CampaignSession.Current))
                {
                    // FG8-EXP-02：步末事务（远征到达）失败、整体回滚到存档 = 换了一份战役状态：这一帧剩下的步不再拿旧状态推进，下一帧按新状态继续。
                    return;
                }
                if (GameClock.Paused)
                {
                    // 步内触发了暂停（紧急通知自动暂停等）：停在这一步，剩下的步退回累计量，继续后再执行。
                    GameClock.RefundSteps(steps - i - 1);
                    break;
                }
            }
            LastFrameSimMs = StepWatch.Elapsed.TotalMilliseconds - before;
            // 目标重算只跟随游戏时间（StepOnce 里按 clock.objective_recompute_seconds）：暂停中不重算，继续后 0.5 游戏秒内补上——
            // 这样“暂停过几次”不会改变目标在哪一步完成（暂停 / 倍速结果与 1x 逐字段一致）。
            // FG1-SIG-03：信号接入过渡（真实时间，暂停中不走）——在模拟推进之后判定“过渡途中目标阵亡”，在被观察地点处理输入之前提交，
            // 提交后下一帧起新机器才收输入。
            Signal.SignalUplinkService.FrameTick(realDt);
            GameLogic.View.SignalLinkView.FrameTick(); // FG1-SIG-04：安全模式头顶图标、地图上的覆盖边缘预警（纯表现）。
            GameLogic.View.OverlayService.FrameTick(); // FG3-LOG-08：8 种叠加层的开关与表现（先于电力 / 信号视图，保证同帧互斥）。
            GameLogic.View.SignalCoverageOverlayView.FrameTick(); // FG1-SIG-07：覆盖网络叠加层（纯表现，网络变了才重画）。
            GameLogic.View.PowerCoverageOverlayView.FrameTick(); // FG3-LOG-06：电力覆盖叠加层（纯表现，电网拓扑变了才重画）。
            GameLogic.View.MachineMorphView.FrameTick(realDt); // FG1-VFX-01：机身形变过渡（真实时间、暂停不走；只推进正在过渡的机器）。
            IWorldSite observed = WorldView.ObservedSite;
            if (observed != null && observed.IsLoaded)
            {
                observed.FrameUpdate(realDt, GameClock.FrameScaledDt);
            }
            WorldView.FrameEnd(state);
        }

        /// <summary>执行 <paramref name="count"/> 个模拟步，不经过镜头与输入（无头推进：自检“不观察任何地点”的对照组，也是正式流程里同一段代码）。</summary>
        public static void StepMany(int count)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            for (int i = 0; i < count; i++)
            {
                StepOnce(state);
                if (!ReferenceEquals(state, CampaignSession.Current))
                {
                    return; // FG8-EXP-02：步末事务失败回滚换了战役状态（同 Frame）。
                }
            }
        }

        /// <summary>当前是否在一个模拟步内部（地点 SimStep / 队伍推进尚未全部完成、时钟尚未提交）。</summary>
        public static bool InStep => _inStep;

        private static bool _inStep;
        private static readonly List<Action> AfterStepActions = new List<Action>();
        private static readonly List<Action> AfterStepRunning = new List<Action>();

        /// <summary>需要“整步提交之后”才能做的事（自动存档：ERD-SAV-002 不得在事务半提交中写入）。
        /// 在模拟步内调用时排到本步末尾（全部地点 + 队伍推进 + 时钟提交之后）按登记顺序执行；不在步内时立即执行。</summary>
        public static void RunAfterStep(Action action)
        {
            if (action == null)
            {
                return;
            }
            if (_inStep)
            {
                AfterStepActions.Add(action);
            }
            else
            {
                action();
            }
        }

        private static void FlushAfterStep()
        {
            if (AfterStepActions.Count == 0)
            {
                return;
            }
            AfterStepRunning.Clear();
            AfterStepRunning.AddRange(AfterStepActions);
            AfterStepActions.Clear();
            foreach (Action action in AfterStepRunning)
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    Log.Error($"[WorldSimulation] 步末动作异常：{e}");
                }
            }
            AfterStepRunning.Clear();
        }

        private static readonly List<Combat.CombatSite> BudgetSites = new List<Combat.CombatSite>(4);
        private static readonly List<Combat.CombatSite> BudgetScratch = new List<Combat.CombatSite>(4);
        private static readonly List<int> BudgetRoles = new List<int>(4);

        /// <summary>FG15-SYS-02（DEBT-EMG2MAT01-05，FGR-EMG-202 / ADR-EMG-001 ⑬）：已载入地点的战斗内核变了（载入 / 卸载 / 重建）才按世界级总上限重分各地点的斑块容量与总线额度。
        /// 每步只比 ≤ 地点数个引用（不分配），与观察无关；扣减顺序 = 推进顺序：家园 → 破碎都市 → 铸造前哨（两处都是远征目的地，按远征地点给）→ 室内场地（按表面 ID）。</summary>
        internal static void RebalanceEmgBudgets()
        {
            BudgetScratch.Clear();
            BudgetRoles.Clear();
            AddBudget(Home != null && Home.IsLoaded ? Home.Combat : null, Combat.CombatSite.EmgRoleHome);
            AddBudget(FracturedCity != null && FracturedCity.IsLoaded ? FracturedCity.Combat : null, Combat.CombatSite.EmgRoleExpedition);
            AddBudget(FoundryOutpost != null && FoundryOutpost.IsLoaded ? FoundryOutpost.Combat : null, Combat.CombatSite.EmgRoleExpedition);
            foreach (InteriorSiteController c in Interiors.Values)
            {
                AddBudget(c != null && c.IsLoaded ? c.Combat : null, Combat.CombatSite.EmgRoleMinor);
            }
            bool same = BudgetScratch.Count == BudgetSites.Count;
            for (int i = 0; same && i < BudgetScratch.Count; i++)
            {
                same = ReferenceEquals(BudgetScratch[i], BudgetSites[i]);
            }
            if (same)
            {
                return;
            }
            BudgetSites.Clear();
            BudgetSites.AddRange(BudgetScratch);
            Combat.CombatSite.ApplyEmgWorldBudgets(BudgetScratch, BudgetRoles);
            EmgBudgetRebalances++;
        }

        /// <summary>重分次数（自检读：只在地点变化时发生）。</summary>
        public static int EmgBudgetRebalances { get; private set; }

        private static void AddBudget(Combat.CombatSite site, int role)
        {
            if (site != null && !site.IsDisposed) // 只经 CombatSite 判（桥接边界：Campaign/Combat 以外不直接碰战斗内核）
            {
                BudgetScratch.Add(site);
                BudgetRoles.Add(role);
            }
        }

        /// <summary>一个固定模拟步：全部已载入地点 + 行进中的队伍，按固定顺序推进 dt = 1 / clock.sim_step_hz 游戏秒。</summary>
        private static void StepOnce(CampaignState state)
        {
            StepWatch.Start();
            long t0 = StepWatch.ElapsedTicks;
            float dt = GameClock.StepSeconds;
            _inStep = true;
            bool stepped = false;
            try
            {
                // FG0-ARCH-06：寻路流水线（格网变化推进镜像 → 到期批次采纳 → 被截断的路线重规划 → 调度下一批），只看步序号。
                NavService.BeginStep(state);
                // FG1-SIG-07：覆盖网络按游戏时间分桶（每 signal.coverage.refresh_seconds）在步首统一重建连通、评估每台机器在不在覆盖里
                // （逐单位在内核 Burst 作业里）——与是否被观察无关；同一步里后面的安全模式判定读的就是这次的结果。
                Signal.SignalCoverageService.BeginStep(state);
                // FG7-ENV-03：天气对传送带 / 管线 / 战斗内核的派生量（沙暴减速、寒潮结冰门槛与散热加成）与顶棚覆盖，在内核步进之前按存档对齐（O(1)；读档后第一步就一致）。
                Env.WeatherService.PreStep(state);
                RebalanceEmgBudgets();
                if (Home != null && Home.IsLoaded)
                {
                    CurrentSiteId = Home.SiteId;
                    Home.SimStep(dt);
                }
                if (FracturedCity != null && FracturedCity.IsLoaded)
                {
                    CurrentSiteId = FracturedCity.SiteId;
                    FracturedCity.SimStep(dt);
                }
                if (FoundryOutpost != null && FoundryOutpost.IsLoaded)
                {
                    CurrentSiteId = FoundryOutpost.SiteId;
                    FoundryOutpost.SimStep(dt);
                }
                // FG8-GEN-02（FGR-ARC-002 / FGR-GEN-042）：室内场地与地表同一步推进（按表面 ID 的固定顺序，与观察无关）。
                foreach (InteriorSiteController c in Interiors.Values)
                {
                    if (c != null && c.IsLoaded)
                    {
                        CurrentSiteId = c.SiteId;
                        c.SimStep(dt);
                    }
                }
                // 行进中的队伍在星球表面（家园所在的表面）上。
                CurrentSiteId = HomeValleyLayout.RegionId;
                WorldTransitSystem.Step(state, dt);
                // FG8-EXP-02：远征队在星球上的行军（锚点解析、到达 / 回家判定、覆盖 / 交战 / 遇敌提示）。成员是家园内核里的真实单位（上面 Home.SimStep 已推进移动与交战），
                // 这里只做判定与事务排队（到达事务在步末执行）；只看步序号，与观察无关，O(成员数)。
                Regions.ExpeditionMarchService.WorldStep(state, dt);
                // FG0-ARCH-06：敌方据点与巡逻（休眠判定、分帧唤醒、活跃的推进一步）。
                WorldOutpostSystem.Step(state, GameClock.Ticks);
                // FG6-DEF-04：突袭导演（触发 → 排定 → 预警 → 出发 → 跟踪），在队伍与据点之后：本步派出的队伍下一步起行进。只看步序号，与观察无关，O(计划数)。
                Defense.RaidDirectorService.WorldStep(state, GameClock.Ticks);
                // FG13-END-03：清洗波次（揭示后 3 波交给突袭导演、周期性轨道打击；只看步序号，与观察无关，每步 O(1)）。
                Endgame.PurgeWaveService.WorldStep(state, GameClock.Ticks);
                // FG13-END-04：白潮滩头（撑过清洗后着陆、持续投送、切断投送；只看步序号，与观察无关，每步 O(1)、每游戏秒 O(滩头记录)）。
                Endgame.BeachheadService.WorldStep(state, GameClock.Ticks);
                // FG13-END-05：先遣旗舰（切断投送后开战、三阶段；只看步序号，与观察无关，每步 O(1)、每游戏秒 O(旗舰记录 + 机器)）。
                Endgame.FlagshipService.WorldStep(state, GameClock.Ticks);
                // FG14-SBX-01：后日谈（每 7 个游戏日一次周期清洗交给突袭导演、坚守统计、核心被毁 = 坚守结束；只看步序号，与观察无关，每步 O(1)、每游戏秒 O(计划 + 结算记录)）。
                Endgame.PostgameService.WorldStep(state, GameClock.Ticks);
                // FG15-SYS-04：成就（每游戏分钟判一次、换战役 / 标脏后的第一步判一次；平时 O(1)，与观察无关）。
                Platform.AchievementService.WorldStep(state, GameClock.Ticks);
                // FG8-EXP-03：领地控制（控制度、首领 → 平定、收复、阵营增援重建、精英残部、骚扰），每 territory.control.sync_seconds 一次 O(领地数)；只看步序号，与观察无关。
                TerritoryControlService.WorldStep(state, GameClock.Ticks);
                // FG9-FAC-01（FGR-FAC-004）：静默反制每个游戏日锁定一次（日切那一步；平时 O(1)）。
                Regions.SilentCounterService.WorldStep(state);
                // FG9-FAC-01：电磁噪声——信号所在的机器第一次进入某片噪声区时提示（每游戏秒一次，O(生效区数)）。
                Env.EmNoiseService.WorldStep(state, GameClock.Ticks);
                // FG9-FAC-02（FGR-FAC-004）：铸造反制每个游戏日锁定一次（日切那一步；平时 O(1)）；熔渣热区——信号所在的机器第一次进入某片时提示（每游戏秒一次）。
                Regions.FoundryCounterService.WorldStep(state);
                Env.SlagHeatService.WorldStep(state, GameClock.Ticks);
                // FG10-FAC-01（FGR-FAC-004）：澄净反制每个游戏日锁定一次（日切那一步；平时 O(1)）；酸沼——信号所在的机器第一次进入某片时提示（每游戏秒一次）。
                Regions.ClarityCounterService.WorldStep(state);
                Regions.OverclockCounterService.WorldStep(state); // FG11-FAC-01（FGR-FAC-004）
                Env.AcidMarshService.WorldStep(state, GameClock.Ticks);
                Env.HeatRadiationService.WorldStep(state, GameClock.Ticks); // FG11-FAC-01：第一次进入高温辐射区提示一次
                // FG10-REG-01：第一次走进有阵营介绍的领地时发一条介绍（每游戏秒一次 O(1)，与观察无关）。
                Regions.TerritoryIntroService.WorldStep(state, GameClock.Ticks);
                // FG10-RAID-01：澄净针对净化塔的突袭触发（澄净领地出现 + 家园有净化塔；每游戏秒一次 O(1)，与观察无关）。
                Defense.ClarityRaidService.WorldStep(state, GameClock.Ticks);
                // FG10-BOSS-01：洗礼塔（湖心平台，星球战斗内核里就地展开）：沉寂时每游戏秒看有没有机器进场；开战中推进灌注 / 反应 / 泄压（每步 O(1)）。
                Regions.BaptismTowerBoss.WorldStep(state, GameClock.Ticks);
                // FG9-ACT1-01（DEBT-FG9FAC01-02）：远征队侦测静默信号点（真据点 + 诱饵中继），每 site.contact.check_seconds 一次 O(队员 × 信号点)；
                // 第一幕节奏台账（FG16 第 2 节）每 pace.check_seconds 一次 O(节奏点)。只看步序号，与观察无关。
                SignalContactService.WorldStep(state, GameClock.Ticks);
                Act1PacingService.WorldStep(state, GameClock.Ticks);
                // FG0-ARCH-02：传送带内核（星球表面）按游戏时间累计推进到自己的 20 Hz（只看步序号，与镜头 / 帧率 / 倍速无关）。
                BeltNetworkService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                // FG3-LOG-05：管线内核与传送带同一节拍（FGR-LOG-090）。
                PipeNetworkService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                // FG4-ECO-02：采集与加工建筑（回收站、提取钻、精炼炉、精炼塔、调配站、废液池）：每 eco.prod.step_ticks 步推进一次、按 eco.prod.sync_seconds 对账流体口；
                // 只看步序号，与观察无关，O(生产建筑数)。放在传送带 / 管线之后：本步端口收到的料、管线送到的流体本步就能用。
                if (Home != null && Home.IsLoaded)
                {
                    Economy.ProductionService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG5-RND-01：仿真实验室（技术数据 → 研究点）与研究队列，与生产建筑同一节拍；只看步序号，与观察无关，O(实验室数 + 队列长度)。
                    Economy.ResearchService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG5-RND-05：监听站破译与情报有效期（与生产建筑同一节拍；只看步序号，与观察无关，O(监听站数 + 情报条数 + 行进队伍数)）。
                    Economy.IntelService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG5-RND-06：黑匣子陈列馆分析（与生产建筑同一节拍；只看步序号，与观察无关，O(陈列馆数 + 已回收黑匣子数)）。
                    Economy.BlackBoxService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG5-RND-03：靶场的仿真投影（各自独立的战斗内核实例，与家园同一时钟；只看步序号，与观察无关）。
                    CurrentSiteId = Home.SiteId;
                    Economy.TestRangeService.WorldStep(state, dt);
                    // FG6-DEF-01：炮塔对账（建成 / 摧毁 / 断电 / 换蓝图 / 管线补给装填），每 turret.sync_seconds 游戏秒一次；只看步序号，与观察无关，O(炮塔数)。
                    // 逐发 / 逐弹体 / 选目标在家园战斗内核的一步里（上面 Home.SimStep）。
                    Defense.TurretService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG8-DROP-01：投送站与投送舱（对账 / 燃油 / 自动补满 / 返程改降每 drop.sync_seconds 一次 O(建筑数 + 站数)；着陆、冷却按事件步，O(1) 到事件步才 O(舱数)）。只看步序号，与观察无关。
                    Regions.DropPodService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG8-OUT-01：己方前哨站对账（认领 / 新开 / 合并 / 删除、全毁通知），每 outpost.sync_seconds 一次；只看步序号，与观察无关，O(前哨站的建筑数)。
                    OwnOutpostService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG6-DEF-02：护盾状态机每步推进（O(护盾数)），防御建筑每 defense.sync_seconds 对账、陷阱每 trap.lay_seconds 铺一轮；只看步序号，与观察无关。
                    // 逐弹体的护盾吸收、场地节拍在上面家园内核的一步里。
                    Defense.DefenseService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG6-DEF-03：维修无人机——每 drone.scan_seconds 对账 + 找目标（O(建筑数 + 受损传送带格)），每步推进出动的无人机（O(出动数)）与补充计时；只看步序号，与观察无关。
                    Defense.RepairDroneService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG6-DEF-05：攻城——到达的队伍展开、溅射每步结算至多 N 格、每 siege.sync_seconds 对账（建筑结构单位、撤退 / 全歼 / 收拢、破墙通知、拦截、驻防交战）；
                    // 只看步序号，与观察无关。逐单位的按职能选目标、流场、破墙、撤退在上面家园内核的一步里（Main/Sim，Burst）。
                    Defense.SiegeService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG8-EXP-03：据点 / 巡逻迎战（机器走近 → 就地展开、全灭 → 摧毁 / 歼灭与掉落、没人 → 收拢），每 siege.sync_seconds 一次 O(醒着的据点 + 巡逻)；逐单位交战在上面的家园内核里。
                    TerritoryControlService.CombatStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG8-LOOT-02：三选一数据包——携带者对账、地上的数据包被走近的机器捡起、回到家园时提示可以分拣；每 loot.pick.check_seconds 一次（只看步序号，与观察无关），没有数据包时 O(1)。
                    Economy.LootPickService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG8-LOOT-03：货舱——在外的远征队自动拾取、黑匣子带回家园即回收、快满 / 已满提示；每 loot.cargo.check_seconds 一次（只看步序号，与观察无关），没有在外的队伍时 O(1)。
                    Economy.CargoService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG8-EXP-05（FGR-EXP-032）：地上的普通战利品 1 个游戏日后被敌方回收（到期前提示一次）；平时 O(1)，到了最近的到期步才扫一遍地面物。只看步序号，与观察无关。
                    Economy.GroundLootExpiry.WorldStep(state, GameClock.Ticks);
                    // FG8-EXP-04（FGR-GEN-033）：剧情遗产所在遗迹点的可达校验（层级寻路，借用空闲的后台通道；走不到就改挑下一处）。只看步序号；全部有结论后 O(遗产数) 早退。
                    Env.HeritageService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG6-LOG-10（FGR-LOG-046）：管线泄漏液洼——取走内核本步的液洼反应（告警），每 logistics.leak.sync_seconds 对账（扩大 / 消退 / 残留到期 / 火烧坏设施）；
                    // 只看步序号，与观察无关，O(液洼数)。逐单位挂标签、液洼遇火整片反应在上面家园内核的一步里（Main/Sim，Burst）。放在攻城之后：本步溅射打穿的管线本步就积起液洼。
                    Logistics.PipeLeakService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG6-DEF-08：残骸去向——每 raid.result.route_seconds 把仓库里的残骸开成送往解析台 / 回收站的送货单；只看步序号，与观察无关。
                    Defense.RaidResultService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    CurrentSiteId = HomeValleyLayout.RegionId;
                }
                // FG4-ECO-01：物品库存采样（净速率），每 eco.flow.sample_seconds 游戏秒一次、只看步序号，与观察无关，O(物品种类)。
                Economy.ItemFlowStats.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                // FG4-ECO-08：持续赤字检查，每 eco.stats.deficit_check_seconds 游戏秒一次、只看步序号，与观察无关，O(检测窗口桶数 × 物品种类)；产量 / 消耗在发生时记账（不每帧遍历）。
                Economy.ProductionStats.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                // FG3-LOG-06：电网按游戏秒积分储能（没有储能时不做事）、按 power.sample_seconds 记曲线——只看步序号，与观察无关，O(电网数)。
                if (Home != null && Home.IsLoaded)
                {
                    HomeValleyPowerGrid.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG4-ECO-06：常驻规则——排队事件每步处理（O(事件数)），条件按 rules.check_seconds 定时检查（不每帧遍历建筑）；只看步序号，与观察无关。
                    Economy.StandingRuleService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                    // FG4-ECO-09：离家报告与远征状态对齐（O(1)）：旧档读档时正在远征却没有报告 → 从此刻开一份；报告开着但远征已不在 → 按“其它方式结束”结算。
                    // FG8-EXP-02：星球上行军的远征也算在外（行军阶段还没有远征地点载入）。
                    Economy.AwayReportService.Reconcile(state, Regions.ExpeditionMarchService.ReportSiteId(state)); // FG11-REG-01：主队那一份（多支在外时地点可能是另一支的）
                }
                // FG7-ENV-01：昼夜——整游戏秒检查是否跨过入夜 / 天亮（O(1)，只看步序号，与观察无关；光照与太阳能由游戏秒直接算出，没有存档状态）。
                Env.DayNightCycle.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                // FG7-ENV-02：静默夜——比较存档里的预警 / 开始 / 结束步（O(1)；开始 / 结束那一步断链、远征队安全模式、突袭、风暴残骸），只看步序号，与观察无关。
                // 放在安全模式退出判定之前：开始那一步进入安全模式的远征机器，本步的退出判定就读到“静默夜中”。
                Env.SilentNightService.WorldStep(state, GameClock.Ticks);
                // FG7-ENV-03：天气——排定、预警 / 开始 / 结束（O(1) 比较整数步），酸雨按游戏分钟批量结算，寒潮结冰告警（每游戏秒）；只看步序号，与观察无关。
                Env.WeatherService.WorldStep(state, GameClock.Ticks);
                // FG12-EVT-01：事件导演——进行中事件的预警 / 时限按整数步比较（O(进行中数)），每 event.director.check_seconds 评估到期、推迟与互斥（读静默夜与突袭导演的状态，故放在它们之后）；只看步序号，与观察无关。
                // FG12-EVT-02：震动值——取走本步的大规模爆炸、按地点检查阈值（80 警告 / 100 请求导演），放在导演之前：本步的请求本步评估。只看步序号，与观察无关。
                Env.VibrationService.WorldStep(state, GameClock.Ticks);
                Env.EventDirectorService.WorldStep(state, GameClock.Ticks);
                // FG12-EVT-02：掘进蠕虫——新倒下的节掉落、钻出地面时建筑受创、死亡 / 潜回地下（O(蠕虫数)；各节就位与地上 / 地下交替在家园内核的一步里）。
                Env.WormEventService.WorldStep(state);
                // FG12-EVT-03：信号幽灵第一次的剧情请求（第 2 幕起、还没来过；O(1)，只看存档）。夺控本身在内核、收尾由夺控结束事件驱动。
                Env.SignalGhostService.WorldStep(state);
                // FG12-EVT-05：诱饵终端的标记器扫描（每游戏秒；O(候选诱饵 × 带标记器的机器)，与单位总数无关），只看步序号与存档。
                Env.DecoyTerminalService.WorldStep(state, GameClock.Ticks);
                // FG7-ENV-04：归还面积里程碑与“受污染”解除（每游戏秒 O(1) 比较；净化本身在上面的生产步里按游戏时间推进），只看步序号，与观察无关。
                Env.PurificationService.WorldStep(state, GameClock.Ticks, GameClock.StepHz);
                // FG1-SIG-03：核心固件冷却（信号侧，按游戏时间）到期——与观察无关，O(信号核槽位数)。
                Signal.SignalUplinkService.SimStep(state);
                // FG1-SIG-06：常规裸跑固件的计次间隔到期（信号侧，按游戏时间，与观察无关），O(1)。
                Signal.RawFirmwareService.SimStep(state);
                // FG1-SIG-04：安全模式退出判定（按游戏时间每 0.5 秒，与观察无关），O(安全模式机器数)。
                Signal.SignalLinkService.SimStep(state);
                stepped = true;
            }
            finally
            {
                CurrentSiteId = null;
                if (!stepped)
                {
                    _inStep = false; // 地点步抛异常：不让“步内”标记卡住，之后的步末动作照常立即执行。
                }
            }
            GameClock.CommitStep(state);
            StepsExecuted++;

            // FG15-UX-02（FG-GAP-117）：步末的目标判定 / 重算发出的通知（“修复归还谷地供电”等）显式记到星球表面（家园所在表面），
            // 与镜头在哪无关（观察与否一致，FGR-BASE-021）。GameRoot.ActiveRegionId 的“镜头所在处”回退只留给界面操作。
            CurrentSiteId = HomeValleyLayout.RegionId;
            try
            {
                // FG8-QST-01：到达 / 停留 / 护送 / 时限类任务每 quest.check_seconds 判定一次——只看步序号（与存档 / 读档 / 观察无关），没有任务状态时 O(1)。
                CampaignObjectiveTracker.WorldStep(state, GameClock.Ticks);
                _objectiveTimer -= dt;
                if (_objectiveTimer <= 0)
                {
                    _objectiveTimer += Math.Max(0.05, GameClock.TuningOr("clock.objective_recompute_seconds", 0.5f));
                    CampaignObjectiveTracker.Recompute(state);
                }
                _activityTimer -= dt;
                if (_activityTimer <= 0)
                {
                    _activityTimer += Math.Max(0.1, GameClock.TuningOr("sim.activity_refresh_seconds", 1f));
                    RefreshActivity(state);
                }
            }
            finally
            {
                CurrentSiteId = null;
            }
            _inStep = false;
            StepWatch.Stop();
            LastStepMs = (StepWatch.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
            if (LastStepMs > MaxStepMs)
            {
                MaxStepMs = LastStepMs;
            }
            // 步末动作（自动存档写盘等）在整步提交之后执行，不计入模拟步耗时。
            FlushAfterStep();
        }

        // ── 活跃区块（FGR-GEN-052 第 1、2 条）──────────────────────────────────────

        /// <summary>重算星球表面的活跃区块：有己方建筑 / 机器的（<see cref="WorldActivity"/>）∪ 被观察的镜头窗口 ∪ 行进中的队伍所在区块。
        /// 只按 sim.activity_refresh_seconds 的间隔算（不每帧逐区块），开销 O(已加载区块 + 机器 + 队伍)。</summary>
        public static void RefreshActivity(CampaignState state)
        {
            if (state == null || !(Home != null && Home.IsLoaded))
            {
                ActiveChunkSet.Clear();
                return;
            }
            HomeGridMap map = HomeGridService.MapFor(state);
            bool planetObserved = WorldView.ObservedSite != null && WorldView.ObservedSite.SurfaceKind == WorldSurfaceKind.Planet;
            GridCell focus = planetObserved ? WorldView.PlanetFocusCell : HomeGridService.CorePivot(state);
            int radius = planetObserved ? Math.Max(0, GridContent.TuningInt("world.view_radius_chunks")) : -1;
            WorldActivity.ActiveChunks(state, map, focus, radius, ActiveChunkSet);
            foreach (TransitGroupRecord g in WorldTransitSystem.Groups(state))
            {
                if (g == null)
                {
                    continue;
                }
                ChunkAddress a = GridMath.Address(new GridCell((int)Math.Floor(g.PosX + 0.5), (int)Math.Floor(g.PosY + 0.5)), map.ChunkSize);
                ActiveChunkSet.Add(HomeGridMap.Key(a.ChunkX, a.ChunkY));
            }
            // FG0-ARCH-06：醒着的巡逻所在区块（“行进中的巡逻”完整模拟；休眠的不计）。
            WorldOutpostSystem.AddActivePatrolChunks(state, map.ChunkSize, ActiveChunkSet);
            ActivityRefreshCount++;
        }
    }
}
