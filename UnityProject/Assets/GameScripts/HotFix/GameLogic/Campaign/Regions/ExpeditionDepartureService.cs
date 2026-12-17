using System;
using System.Collections.Generic;
using System.Linq;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Content;
using GameLogic.Core;
using GameLogic.Stage;
using TEngine;
using UnityEngine;
using GameLogic.Localization;

namespace GameLogic.Campaign.Regions
{
    /// <summary>ER5-EXP-01 STORY-EXECUTION-CARDS.md：远征准备面板的数据源 + 出发确认事务的唯一实现。
    ///
    /// ── 与 ER5-REGION-01 的分工（DIGEST 已登记，非本 Story 自行裁剪）──
    /// <see cref="FracturedCityController.Enter"/> 是"最小可用切场入口"（把已经决定好的 LogicId 列表
    /// 转移过去），本类是它前面缺的那一层：真正的人数/装配/带宽/武器/货位校验、工作机中断确认、
    /// 冻结输入→自动安全存档→出发快照→区域卸载/载入→机器生成/装配登记→控制恢复→解冻的完整编排，
    /// 以及"只有整个切换成功才增加 expeditionCount；中途任何异常回出发前档"的事务保证。
    ///
    /// ── 回滚机制 ──
    /// "出发前档"就是本类在冻结输入后立即触发的 <see cref="CampaignAutoSaveService.SaveAuto"/>
    /// （<see cref="SaveReason.ExpeditionDepartConfirm"/>）——这正是 ERD-SAV-002 六类自动存档点之一，
    /// 不是本类另起的第二套快照机制。切换过程中任何一步失败，直接复用 ER1-SAVE-02 已验证的
    /// <see cref="CampaignRestoreOrchestrator.Restore"/> 从刚写的这份档重新读回内存（同一条"回出发前档"
    /// 路径，不再手写一套并行的深拷贝/回滚逻辑）。
    ///
    /// ── 装配登记的真实必要性（不是仪式性步骤）──
    /// <see cref="HomeValleyController.Exit"/> 会无条件 <see cref="MachineLoadoutRegistry.Clear"/>
    /// （区域卸载与登记表解绑成对，ER4-BLP-02 既定纪律），而 <see cref="FracturedCityController.Enter"/>
    /// 此前不会重新登记——这意味着"区域卸载/载入"这一步如果不显式补登记，出征机器进入破碎都市后
    /// 会立刻查不到自己的装配（<see cref="MachineLoadoutRegistry.Resolve"/> 拒绝生成默认强力替身），
    /// 战斗直接失效。本 Story 在 <see cref="FracturedCityController.Enter"/> 内补上这一步（见该类），
    /// 本类调用它、不重复实现。</summary>
    public static class ExpeditionDepartureService
    {
        /// <summary>战役目标 OBJ-04（"至少 3 台机器可以出征"）与 journey 机器人使用的名单门槛，不是派遣硬约束。</summary>
        public const int MinRosterSize = 3;
        /// <summary>FG8-EXP-01（FGR-EXP-001 硬约束 / FG08:40）：派遣硬约束“至少一台机器”。
        /// <see cref="ValidateRoster"/> 与检查单共用它；与 <see cref="MinRosterSize"/> 分开，避免改动 OBJ-04 战役目标。
        /// FG8-EXP-01 Opus 返工：没有固定人数上限（Demo 的 5 台上限已删除），人数只受信号带宽约束（FGR-EXP-001“人数在信号带宽允许范围内”）。</summary>
        public const int MinDepartureSize = 1;

        /// <summary>ER6-REGION-01：本类此前硬编码目标破碎都市（DIGEST 已登记的已知缺口），现推广为
        /// 支持第二次出征目标铸造前哨外围。None＝两区域都还 Locked（还没修信号塔/生产 ERC-003，或
        /// 还没保存跨派系蓝图/改造 ERC-003）；进攻核心分区不是"出发去一个新地图"，是同一
        /// foundry_outpost 会话内的门禁（见 <see cref="FoundryOutpostRegion.CanEnterCoreZone"/>），
        /// 不在本枚举范围内。</summary>
        public enum ExpeditionTarget
        {
            None = 0,
            SilentRuins = 1,
            FoundryOutpost = 2,
        }

        /// <summary>目的地对应的地点 ID。</summary>
        public static string TargetSiteId(ExpeditionTarget target) => target == ExpeditionTarget.FoundryOutpost ? FoundryOutpostLayout.RegionId : FracturedCityLayout.RegionId;

        /// <summary>FG8-EXP-01 修复轮（卡片结果“指定目的地”）：可派的目的地＝当前非 Locked 的区域，
        /// 按默认优先级排序（铸造前哨外围在前，与旧的自动解析一致）。派遣准备面板的目的地下拉框只列这些；
        /// 已清理的破碎都市仍列出（可以再派，ADR-EXP-001 第 6 节待用户复核）。</summary>
        public static ExpeditionTarget[] ReachableTargets(CampaignState state)
        {
            if (state == null)
            {
                return Array.Empty<ExpeditionTarget>();
            }
            var list = new List<ExpeditionTarget>(2);
            RegionRecord foundry = FoundryOutpostRegion.Find(state);
            if (foundry != null && foundry.State != RegionState.Locked)
            {
                list.Add(ExpeditionTarget.FoundryOutpost);
            }
            RegionRecord fractured = FracturedCityRegion.Find(state);
            if (fractured != null && fractured.State != RegionState.Locked)
            {
                list.Add(ExpeditionTarget.SilentRuins);
            }
            return list.ToArray();
        }

        /// <summary>目标解析：<paramref name="requested"/> 有值且仍可派（<see cref="ReachableTargets"/> 含它）时以它为目标（玩家在面板里指定的），
        /// 否则回落到默认优先级（与旧行为一致）；没有任何可派区域＝None。</summary>
        public static ExpeditionTarget ResolveTarget(CampaignState state, ExpeditionTarget? requested = null)
        {
            ExpeditionTarget[] reachable = ReachableTargets(state);
            if (reachable.Length == 0)
            {
                return ExpeditionTarget.None;
            }
            if (requested.HasValue && Array.IndexOf(reachable, requested.Value) >= 0)
            {
                return requested.Value;
            }
            return reachable[0];
        }

        /// <summary>FG8-EXP-01（FGR-EXP-001 硬约束“目的地已探索或在迷雾边缘”）：区域级近似。
        /// 区域站点是局部坐标、不在家园网格上，没有世界区块掩码可查，因此按区域状态分三档：
        /// 未开放＝Locked（硬拦；Locked 只由进度条件决定，与探索无关，所以检查单写的是真实解锁条件，不叫玩家去探索）；
        /// 迷雾边缘＝Available（已开放、尚未进入过，可派，检查单提醒）；已探索＝Active / Cleared（可派）。
        /// 地图级迷雾边缘（区块探索掩码）未接入，见 DEBT-FG8EXP01-06（承接 FG8-EXP-02）。</summary>
        public enum DestinationFog
        {
            DeepFog = 0,
            FogEdge = 1,
            Explored = 2,
        }

        public static DestinationFog ClassifyDestination(CampaignState state, ExpeditionTarget target)
        {
            if (state == null)
            {
                return DestinationFog.DeepFog;
            }
            RegionRecord region = target == ExpeditionTarget.FoundryOutpost ? FoundryOutpostRegion.Find(state)
                : target == ExpeditionTarget.SilentRuins ? FracturedCityRegion.Find(state)
                : null;
            if (region == null || region.State == RegionState.Locked)
            {
                return DestinationFog.DeepFog;
            }
            return region.State == RegionState.Available ? DestinationFog.FogEdge : DestinationFog.Explored;
        }

        /// <summary>"主作战组件"＝会伤敌的主组件（连射器/切割束/铸造重炮）。维修束是主组件但
        /// "只修友军不能伤敌"（DEMO-CONTENT-LOCK.md §5），不算战斗力。FG8-EXP-01 Opus 返工起“没有主武器”是检查单
        /// 提醒（遇敌无法还手），不再拦出发。</summary>
        private static readonly HashSet<string> WeaponPrimaryIds = new HashSet<string>
        {
            ComponentCatalog.CompGunId, ComponentCatalog.CompBeamId, ComponentCatalog.CompCannonId,
        };

        /// <summary>"不可中断任务"的真实判定：<see cref="HomeValleyWorkOrders.TryCreateEmergencyRepair"/>
        /// 产出的紧急免费修复——唯一识别特征是 <see cref="WorkOrderRecord.ResourceTransactionId"/> 为空
        /// （常规 Repair 订单必然有一笔 <see cref="CampaignEconomyLedger"/> 事务 id，只有紧急救援机的
        /// 免费修复没有，见该方法类注释）。这台机器（<see cref="HomeValleyLayout.ErcRescueChassisId"/>）
        /// 由 <see cref="HomeValleySoftlockGuard"/> 在经济卡死时自动生成，专门去修当前最急的 Damaged
        /// 建筑；此刻把它拉去出征等于放弃唯一的破局手段，这是系统里真正"打断即不可逆"的场景——不是
        /// 核心维修（Core 从未出现在 <see cref="HomeValleyLayout.RepairProfile"/> 里，实测确认核心在
        /// 当前内容锁定表下不会进入可修复的 Damaged 态，"打断核心抢修"这个设想在现有产品范围内根本
        /// 不会发生，用它当判定条件是空判据）。</summary>
        internal static bool IsUninterruptibleOrder(WorkOrderRecord order) =>
            order != null && order.Kind == WorkOrderKind.Repair && string.IsNullOrEmpty(order.ResourceTransactionId);

        /// <summary>FG8-EXP-01（FGR-EXP-001 提醒“机器伤势”）：生命低于重伤线（<c>exp.check.severe_health_pct</c> × 最大生命）。
        /// Opus 返工：按规格这是**提醒**（可以无视），不拦派遣；检查单逐台点名并写明后果，面板状态栏也标出。唯一判定点。</summary>
        public static bool IsSeverelyDamaged(MachineRecord record)
        {
            if (record == null || record.MaxHealth <= 0f)
            {
                return false;
            }
            return record.Health < record.MaxHealth * SeverePct;
        }

        /// <summary>重伤线（0～1，Luban 调参 <c>exp.check.severe_health_pct</c>）。</summary>
        public static float SeverePct =>
            GameLogic.Campaign.Grid.GridContent.TryGetTuning("exp.check.severe_health_pct", out float v) ? v : 0.25f;

        // ── 单机情报（面板展示 + 校验共用同一份解析结果，不允许面板和校验各算一套数字）───────

        public readonly struct MachineIntel
        {
            public readonly int LogicId;
            public readonly int DisplayNumber;
            public readonly string ChassisId;
            public readonly string BlueprintId;
            public readonly int BlueprintVersion;
            public readonly float Health;
            public readonly float MaxHealth;
            public readonly int CargoSlots;
            public readonly float BandwidthCost;
            public readonly bool HasWeapon;
            public readonly bool IsAlive;
            public readonly bool IsInFactory;
            public readonly bool InHomeRegion;
            public readonly string CurrentWorkOrderId;
            public readonly WorkOrderKind? BusyKind;
            public readonly bool BusyUninterruptible;
            public readonly bool Eligible;
            public readonly string IneligibleReason;

            public MachineIntel(int logicId, int displayNumber, string chassisId, string blueprintId,
                int blueprintVersion, float health, float maxHealth, int cargoSlots, float bandwidthCost,
                bool hasWeapon, bool isAlive, bool isInFactory, bool inHomeRegion, string currentWorkOrderId,
                WorkOrderKind? busyKind, bool busyUninterruptible, bool eligible, string ineligibleReason)
            {
                LogicId = logicId;
                DisplayNumber = displayNumber;
                ChassisId = chassisId;
                BlueprintId = blueprintId;
                BlueprintVersion = blueprintVersion;
                Health = health;
                MaxHealth = maxHealth;
                CargoSlots = cargoSlots;
                BandwidthCost = bandwidthCost;
                HasWeapon = hasWeapon;
                IsAlive = isAlive;
                IsInFactory = isInFactory;
                InHomeRegion = inHomeRegion;
                CurrentWorkOrderId = currentWorkOrderId;
                BusyKind = busyKind;
                BusyUninterruptible = busyUninterruptible;
                Eligible = eligible;
                IneligibleReason = ineligibleReason;
            }
        }

        /// <summary>单台机器的静态情报解析——面板列表与 <see cref="ValidateRoster"/> 唯一共用来源。
        /// 不查 <see cref="MachineLoadoutRegistry"/>（那张表只在机器已经登记过时才有数据，归还谷地
        /// 机器随时可能因为刚从工厂驶出而尚未走过 <c>HomeValleyController.Enter</c> 的整批登记），
        /// 直接读 <see cref="MachineRecord.BlueprintId"/>/<see cref="MachineRecord.BlueprintVersion"/>
        /// 现场解析 <see cref="BlueprintVersionRecord"/>——与 <see cref="MachineLoadoutRegistry.Resolve"/>
        /// 读的是同一份底层数据，只是不经过那张登记表的中间状态。</summary>
        public static MachineIntel BuildIntel(CampaignState state, MachineRecord record)
        {
            // FG8-LOOT-03（FGR-LOOT-030“货舱容量来自底盘和货舱结构模块”）：与货舱界面、自动拾取同一个容量（不再读 Demo 的每型货位表）。
            int cargoSlots = Economy.LootPickCatalog.CapacityOf(state, record);
            HomeValleyLayout.MachineBandwidthCost.TryGetValue(record.ChassisId, out float baseBandwidth);

            // 总带宽＝机型基础占用（HomeValleyLayout.MachineBandwidthCost）+ 装配额外加成
            // （BlueprintVersionRecord.BandwidthCost，目前唯一来源是信号中继结构）——两者独立叠加，
            // 见 HomeValleyLayout.MachineBandwidthCost 类注释，不能只读其中一个。
            float bandwidthCost = baseBandwidth;
            bool hasWeapon = false;
            if (!string.IsNullOrEmpty(record.BlueprintId))
            {
                BlueprintRecord bp = BlueprintEditorService.Find(state, record.BlueprintId);
                BlueprintVersionRecord version = bp?.Versions?.FirstOrDefault(v => v.Version == record.BlueprintVersion);
                if (version != null)
                {
                    bandwidthCost += version.BandwidthCost;
                    hasWeapon = !string.IsNullOrEmpty(version.PrimaryId) && WeaponPrimaryIds.Contains(version.PrimaryId);
                }
            }

            WorkOrderRecord activeOrder = HomeValleyWorkOrders.FindActiveOrderForMachine(state, record.LogicId);
            bool uninterruptible = IsUninterruptibleOrder(activeOrder);

            // FG11-REG-01（FG-GAP-016）：正在星球上行军的别的远征队成员虽然 RegionId 还是家园，但已经出门——不能再编进这一支。
            bool inHomeRegion = record.RegionId == HomeValleyLayout.RegionId && !ExpeditionMarchService.IsMarchMember(state, record.LogicId);
            // FG8-EXP-01 Opus 返工：伤势只是提醒（FGR-EXP-001），不影响可派资格；不可派的只有“此刻不在可派位置”的机器。
            bool eligible = record.IsAlive && inHomeRegion && !record.IsInFactory && !uninterruptible;
            string ineligibleReason = eligible ? null
                : !record.IsAlive ? "dead"
                : !inHomeRegion ? "already-deployed:" + record.RegionId
                : record.IsInFactory ? "in-factory"
                : "busy-uninterruptible:" + activeOrder.WorkOrderId;

            return new MachineIntel(record.LogicId, record.DisplayNumber, record.ChassisId, record.BlueprintId,
                record.BlueprintVersion, record.Health, record.MaxHealth, cargoSlots, bandwidthCost, hasWeapon,
                record.IsAlive, record.IsInFactory, inHomeRegion, activeOrder?.WorkOrderId,
                activeOrder?.Kind, uninterruptible, eligible, ineligibleReason);
        }

        // ── 面板快照 ─────────────────────────────────────────────────────────────

        public readonly struct PrepSnapshot
        {
            public readonly bool RegionReachable;
            public readonly string BlockedReason;
            public readonly MachineIntel[] Machines;
            public readonly float BandwidthCapacity;
            public readonly int MinRecommendedCargoSlots;
            public readonly string EnemyIntelText;
            public readonly float EnemyAlertLevel;
            public readonly int ExpeditionCount;
            /// <summary>ER6-REGION-01：本次出征目标区域，供 UI 显示正确的目标名/敌情，不再硬编码
            /// "破碎都市"。</summary>
            public readonly ExpeditionTarget Target;
            /// <summary>DEMO-CONTENT-LOCK.md 行203"第二次准备：'外围侦察，重炮回收后撤离；主核心区
            /// 暂不可进入'"——目标明确文案，Target 为 FoundryOutpost 时给出。</summary>
            public readonly string ObjectivePreviewText;

            /// <summary>ER6-ADAPT-01：<see cref="EnemyAdaptationService.ComputeAdaptation"/> 的实时预览
            /// （未锁定，出发确认时才真正写入 <see cref="RegionRecord.AdaptationId"/>）。DEMO-CONTENT-LOCK.md
            /// 行205"第三次准备：敌方反制名、来源和具体应对建议；未见情报时显示None"——恒为
            /// <see cref="AdaptationCatalog.None"/> 时四个文案字段自然落到"无反制"那一条，不需要调用方
            /// 额外判空。</summary>
            public readonly string AdaptationId;
            public readonly string AdaptationDisplayName;
            public readonly string AdaptationSourceText;
            public readonly string AdaptationHazardText;
            public readonly string AdaptationCounterHintText;
            /// <summary>ER6-ADAPT-01 STORY-EXECUTION-CARDS.md 第3条"90暴露额外入口护甲机单独预告，
            /// 不把它伪装成adaptation"——独立字段，不并入上面四个 Adaptation* 字段。</summary>
            public readonly bool CoreReinforcementForecast;
            public readonly string CoreReinforcementForecastText;

            public PrepSnapshot(bool regionReachable, string blockedReason, MachineIntel[] machines,
                float bandwidthCapacity, int minRecommendedCargoSlots, string enemyIntelText,
                float enemyAlertLevel, int expeditionCount, ExpeditionTarget target, string objectivePreviewText,
                string adaptationId, string adaptationDisplayName, string adaptationSourceText,
                string adaptationHazardText, string adaptationCounterHintText,
                bool coreReinforcementForecast, string coreReinforcementForecastText)
            {
                RegionReachable = regionReachable;
                BlockedReason = blockedReason;
                Machines = machines;
                BandwidthCapacity = bandwidthCapacity;
                MinRecommendedCargoSlots = minRecommendedCargoSlots;
                EnemyIntelText = enemyIntelText;
                EnemyAlertLevel = enemyAlertLevel;
                ExpeditionCount = expeditionCount;
                Target = target;
                ObjectivePreviewText = objectivePreviewText;
                AdaptationId = adaptationId;
                AdaptationDisplayName = adaptationDisplayName;
                AdaptationSourceText = adaptationSourceText;
                AdaptationHazardText = adaptationHazardText;
                AdaptationCounterHintText = adaptationCounterHintText;
                CoreReinforcementForecast = coreReinforcementForecast;
                CoreReinforcementForecastText = coreReinforcementForecastText;
            }
        }

        /// <summary>
        /// FG9-DATA-01：出征情报的敌人一栏——按编成表 base 行出现的敌人类型（保持编成顺序）逐类写“名称 x存活数（HP耐久，特征）”。
        /// 区域还没播种（首次进入前）时按编成数展示（“没播种”不等于“没有敌人”）；已播种后是真实存活数。
        /// 名称 / 特征来自文本键（fg.TbMechEnemy.nameKey / traitKey），耐久来自表 × 难度倍率。O(编成行 + 区域敌人)，只在开面板时调用。
        /// </summary>
        public static string BuildEnemyIntel(CampaignState state, string regionId)
        {
            var order = new List<string>();
            var planned = new Dictionary<string, int>();
            foreach (GameConfig.fg.EnemyEncounter enc in EnemyDefs.Encounters(regionId, EnemyDefs.ConditionBase))
            {
                if (!planned.ContainsKey(enc.EnemyTypeId))
                {
                    order.Add(enc.EnemyTypeId);
                    planned[enc.EnemyTypeId] = 0;
                }
                planned[enc.EnemyTypeId]++;
            }
            bool seeded = state?.RegionEnemies != null && state.RegionEnemies.Any(e => e != null && e.RegionId == regionId);
            var parts = new List<string>();
            foreach (string typeId in order)
            {
                if (!EnemyDefs.TryGet(typeId, out GameConfig.fg.MechEnemy row))
                {
                    continue;
                }
                int count = seeded ? state.RegionEnemies.Count(e => e != null && e.RegionId == regionId && e.EnemyTypeId == typeId && e.IsAlive) : planned[typeId];
                string name = Localization.GameText.Get(row.NameKey);
                string hp = EnemyDefs.SeedHealth(state, row).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
                string trait = EnemyDefs.TraitText(row);
                parts.Add(trait == null
                    ? Localization.GameText.Format("expedition.intel.enemy_plain", name, count, hp)
                    : Localization.GameText.Format("expedition.intel.enemy", name, count, hp, trait));
            }
            // FG9-ACT1-01 修复轮：生成内容的世界里，地点外圈还有领地驻军（第一次去之前就写明，B06 不静默）。
            string garrison = state != null ? SiteGarrisonService.IntelLine(state, regionId) : string.Empty;
            if (!string.IsNullOrEmpty(garrison))
            {
                parts.Add(garrison);
            }
            return string.Join(Localization.GameText.Get("expedition.intel.sep"), parts);
        }

        /// <summary>ER6-ADAPT-01：三份面板快照共用同一份反制情报计算——"面板显示与出发时锁定必须是
        /// 同一套算法"，不允许面板自己再算一遍。<paramref name="state"/> 为 null 时直接给 None 默认值，
        /// 不调用 <see cref="EnemyAdaptationService.ComputeAdaptation"/>（该方法本身也对 null 安全，这里
        /// 提前短路只是避免无意义的一次函数调用）。</summary>
        private static (string id, string name, string source, string hazard, string counter,
            bool reinforcement, string reinforcementText) BuildAdaptationDisplay(CampaignState state)
        {
            if (state == null)
            {
                AdaptationCatalog.AdaptationInfo noneInfo = AdaptationCatalog.Describe(AdaptationCatalog.None);
                return (AdaptationCatalog.None, noneInfo.DisplayName, noneInfo.SourceText, noneInfo.HazardText,
                    noneInfo.CounterHintText, false, null);
            }
            // FG9-FAC-02（FGR-FAC-004）：与出发时锁定同一个值——当天的铸造反制（只读预览，不锁定）。
            string counter = FoundryCounterService.PeekLocked(state);
            string adaptationId = FoundryCounterService.AdaptationPart(counter);
            AdaptationCatalog.AdaptationInfo info = AdaptationCatalog.Describe(adaptationId);
            if (counter == Content.EnemyDefs.ConditionCounterAntiAir || counter == Content.EnemyDefs.ConditionCounterMinefield)
            {
                // 新增的两种对策（对空加强 / 雷区）：名称 / 来源 / 应对走文本键（Demo 四态的文案仍在 AdaptationCatalog）。
                bool aa = counter == Content.EnemyDefs.ConditionCounterAntiAir;
                info = new AdaptationCatalog.AdaptationInfo(counter, FoundryCounterService.CounterName(counter), Localization.GameText.Get("foundry.counter.source"),
                    Localization.GameText.Get(aa ? "foundry.counter.antiair.hazard" : "foundry.counter.minefield.hazard"),
                    Localization.GameText.Get(aa ? "foundry.counter.antiair.hint" : "foundry.counter.minefield.hint"));
                adaptationId = counter;
            }
            bool reinforcement = CampaignExposureLedger.HasReachedCoreReinforcement(state);
            string reinforcementText = reinforcement
                ? GameText.Get("expedition.depart.signal_exposure_passed_90") +
                  GameText.Get("expedition.depart.a_warning_before_departure")
                : null;
            return (adaptationId, info.DisplayName, info.SourceText, info.HazardText, info.CounterHintText,
                reinforcement, reinforcementText);
        }

        /// <summary>面板展示用的整份快照。<paramref name="state"/> 为空或区域尚未 Available 时
        /// <see cref="PrepSnapshot.RegionReachable"/> 为假并给出 <see cref="PrepSnapshot.BlockedReason"/>，
        /// 面板据此只显示"未解锁"而不是空列表。</summary>
        public static PrepSnapshot BuildPrepSnapshot(CampaignState state, ExpeditionTarget? requested = null)
        {
            if (state == null)
            {
                return new PrepSnapshot(false, "no-active-campaign", Array.Empty<MachineIntel>(), 0f, 0, null, 0f, 0,
                    ExpeditionTarget.None, null, AdaptationCatalog.None, null, null, null, null, false, null);
            }

            ExpeditionTarget target = ResolveTarget(state, requested);
            // FG11-REG-01（FG-GAP-016）：可以同时有多支远征队在外（留在家园的机器照常编队派遣）；只有选中的目的地已有队伍在去 / 在里面时不能派，
            // 给出明确原因（换一个目的地，或等那支撤离）而不是让按钮静默失效。
            if (target != ExpeditionTarget.None && ExpeditionMarchService.SiteTaken(state, TargetSiteId(target)))
            {
                RegionRecord underway = target == ExpeditionTarget.FoundryOutpost ? FoundryOutpostRegion.Find(state) : FracturedCityRegion.Find(state);
                return new PrepSnapshot(false, "destination-busy", Array.Empty<MachineIntel>(),
                    HomeValleySignal.BandwidthCapacity(state), 0, null, underway?.EnemyAlertLevel ?? 0f,
                    underway?.ExpeditionCount ?? 0, ExpeditionTarget.None, null,
                    AdaptationCatalog.None, null, null, null, null, false, null);
            }
            if (target == ExpeditionTarget.None)
            {
                RegionRecord fractured = FracturedCityRegion.Find(state);
                return new PrepSnapshot(false, "region-locked", Array.Empty<MachineIntel>(),
                    HomeValleySignal.BandwidthCapacity(state), 0, null, fractured?.EnemyAlertLevel ?? 0f,
                    fractured?.ExpeditionCount ?? 0, ExpeditionTarget.None, null,
                    AdaptationCatalog.None, null, null, null, null, false, null);
            }

            MachineIntel[] machines = MachineRegistry.AllRecords
                .Where(m => m != null && m.IsAlive && m.RegionId == HomeValleyLayout.RegionId)
                .OrderBy(m => m.DisplayNumber)
                .Select(m => BuildIntel(state, m))
                .ToArray();

            if (target == ExpeditionTarget.FoundryOutpost)
            {
                RegionRecord foundry = FoundryOutpostRegion.Find(state);
                // FG9-DATA-01：情报按编成表 base 行与敌人表生成（名称 / 耐久 / 特征全部走表与文本键），不再逐 ID 拼字符串。
                string foundryIntel = BuildEnemyIntel(state, FoundryOutpostLayout.RegionId);

                // ER6-ADAPT-01：第二次出征起（目标已切到铸造前哨外围）才有"上次战斗暴露"这个前提——
                // 见 EnemyAdaptationService 类注释范围裁决，第一次出征（破碎都市）恒 None，走下面的
                // else 分支不调用 ComputeAdaptation。
                var adapt = BuildAdaptationDisplay(state);

                return new PrepSnapshot(true, null, machines, HomeValleySignal.BandwidthCapacity(state),
                    MinRecommendedCargoSlots(target, foundry), foundryIntel, foundry?.EnemyAlertLevel ?? 0f,
                    foundry?.ExpeditionCount ?? 0, target,
                    GameText.Get("expedition.depart.scout_the_outskirts_recover"),
                    adapt.id, adapt.name, adapt.source, adapt.hazard, adapt.counter,
                    adapt.reinforcement, adapt.reinforcementText);
            }

            RegionRecord region = FracturedCityRegion.Find(state);
            // 敌人是内容锁定表里固定的 2 侦察机+1 干扰机（不随机变化），首次进入前
            // RegionEnemies 尚未播种（EnsureEnemiesSeeded 在 FracturedCityController.Enter 内），
            // 此时展示固定编制而不是"x0"——"没播种"不等于"这个区域没有敌人"，否则第一次准备面板
            // 会误导玩家以为区域已清空。已播种后展示真实存活数，随敌人被击破递减。
            string intel = BuildEnemyIntel(state, FracturedCityLayout.RegionId);

            // ER6-ADAPT-01：第一次出征（破碎都市）没有"上次战斗"这个前提，恒 None——不调用
            // EnemyAdaptationService.ComputeAdaptation，直接用 None 的文案兜底（AC-ADP-001"无历史为
            // None"字面要求）。90暴露核心增援预告与本次出征目标无关，仍照常计算展示。
            AdaptationCatalog.AdaptationInfo noneInfo = AdaptationCatalog.Describe(AdaptationCatalog.None);
            bool reinforcementForecast = CampaignExposureLedger.HasReachedCoreReinforcement(state);
            string reinforcementForecastText = reinforcementForecast
                ? GameText.Get("expedition.depart.signal_exposure_passed_90_2")
                : null;

            return new PrepSnapshot(true, null, machines, HomeValleySignal.BandwidthCapacity(state),
                MinRecommendedCargoSlots(target, region), intel, region.EnemyAlertLevel, region.ExpeditionCount,
                target, GameText.Get("expedition.depart.fractured_city_scout_bring"),
                AdaptationCatalog.None, noneInfo.DisplayName, noneInfo.SourceText, noneInfo.HazardText,
                noneInfo.CounterHintText, reinforcementForecast, reinforcementForecastText);
        }

        /// <summary>DEMO-CONTENT-LOCK.md §2.3："第一次出征必需标记器、协议数据盒和三箱废料共5货位；
        /// 第二次出征必需重炮与三箱废料共4货位。"仅供面板展示参考，不是出发硬性拦截项——关键物要在
        /// 区域内才能拾取，出发时机器货舱通常还是空的。铸造前哨外围自己的 <see cref="RegionRecord.ExpeditionCount"/>
        /// 从 0 起（它是"第二次"全局出征但对它自己是"第一次"进入），不能沿用破碎都市那套
        /// "ExpeditionCount&lt;=0 即 5 货位"的判据，按 <paramref name="target"/> 直接分流。</summary>
        public static int MinRecommendedCargoSlots(ExpeditionTarget target, RegionRecord region)
        {
            // FG8-LOOT-03：建议容量换成正式版货舱空间单位（初值在 fg.TbHomeTuning expedition.cargo.suggest_*，FG16 调参）。
            float first = Grid.GridContent.TryGetTuning("expedition.cargo.suggest_first", out float f) ? f : 16f;
            float later = Grid.GridContent.TryGetTuning("expedition.cargo.suggest", out float l) ? l : 12f;
            if (target == ExpeditionTarget.FoundryOutpost)
            {
                return Math.Max(1, (int)Math.Round(later));
            }
            return Math.Max(1, (int)Math.Round((region?.ExpeditionCount ?? 0) <= 0 ? first : later));
        }

        // ── 出发校验 ─────────────────────────────────────────────────────────────

        public readonly struct RosterValidation
        {
            public readonly bool Success;
            public readonly string[] BlockingReasons;
            public readonly int[] BusyInterruptibleLogicIds;
            public readonly int TotalCargoSlots;
            public readonly float TotalBandwidth;
            public readonly float BandwidthCapacity;
            public readonly bool HasWeapon;

            public RosterValidation(bool success, string[] blockingReasons, int[] busyInterruptibleLogicIds,
                int totalCargoSlots, float totalBandwidth, float bandwidthCapacity, bool hasWeapon)
            {
                Success = success;
                BlockingReasons = blockingReasons ?? Array.Empty<string>();
                BusyInterruptibleLogicIds = busyInterruptibleLogicIds ?? Array.Empty<int>();
                TotalCargoSlots = totalCargoSlots;
                TotalBandwidth = totalBandwidth;
                BandwidthCapacity = bandwidthCapacity;
                HasWeapon = hasWeapon;
            }
        }

        /// <summary>FG8-EXP-01 Opus 返工：硬约束按 FGR-EXP-001 只有“至少一台”“人数在带宽允许范围内”（目的地由 <see cref="TryDepart"/> 的
        /// <see cref="ResolveTarget"/> 判定）；另外拦“机器此刻不在可派位置”（已阵亡 / 不在家园 / 在工厂 / 不可中断的抢修 / 重复 / 不存在）。
        /// Demo 的人数上限 5、无武器、无货舱、本卡初版的伤势下限都已改为检查单提醒（<see cref="ExpeditionChecklistService"/>），不再拦。
        /// 逐项列出全部阻塞原因（不是发现第一条就短路返回）——DEMO-IMPLEMENTATION-SPEC.md
        /// §出征准备"失败时逐项列出阻塞，不只禁用按钮"。<see cref="RosterValidation.BusyInterruptibleLogicIds"/>
        /// 非空且 <see cref="RosterValidation.BlockingReasons"/> 为空时，调用方（UI/<see cref="TryDepart"/>）
        /// 应先走确认中断流程，不是硬阻塞。</summary>
        public static RosterValidation ValidateRoster(CampaignState state, IReadOnlyList<int> selectedLogicIds)
        {
            var reasons = new List<string>();
            selectedLogicIds ??= Array.Empty<int>();

            if (selectedLogicIds.Count < MinDepartureSize)
            {
                reasons.Add($"roster-too-small:need>={MinDepartureSize}:have={selectedLogicIds.Count}");
            }

            var seen = new HashSet<int>();
            var busyInterruptible = new List<int>();
            int totalCargo = 0;
            float totalBandwidth = 0f;
            bool hasWeapon = false;

            foreach (int logicId in selectedLogicIds)
            {
                if (!seen.Add(logicId))
                {
                    reasons.Add($"duplicate-selection:{logicId}");
                    continue;
                }
                if (!MachineRegistry.TryGetRecord(logicId, out MachineRecord record))
                {
                    reasons.Add($"machine-unknown:{logicId}");
                    continue;
                }

                MachineIntel intel = BuildIntel(state, record);
                if (!intel.IsAlive)
                {
                    reasons.Add($"machine-dead:{logicId}");
                    continue;
                }
                if (!intel.InHomeRegion)
                {
                    reasons.Add($"machine-already-deployed:{logicId}");
                    continue;
                }
                if (intel.IsInFactory)
                {
                    reasons.Add($"machine-in-factory:{logicId}");
                    continue;
                }
                if (intel.BusyUninterruptible)
                {
                    reasons.Add($"machine-busy-uninterruptible:{logicId}:{intel.CurrentWorkOrderId}");
                    continue;
                }
                totalCargo += intel.CargoSlots;
                totalBandwidth += intel.BandwidthCost;
                hasWeapon |= intel.HasWeapon;
                if (intel.BusyKind.HasValue)
                {
                    busyInterruptible.Add(logicId);
                }
            }

            float bandwidthCapacity = HomeValleySignal.BandwidthCapacity(state);
            if (totalBandwidth > bandwidthCapacity)
            {
                reasons.Add($"bandwidth-exceeded:need={totalBandwidth:F0}:cap={bandwidthCapacity:F0}");
            }

            return new RosterValidation(reasons.Count == 0, reasons.ToArray(), busyInterruptible.ToArray(),
                totalCargo, totalBandwidth, bandwidthCapacity, hasWeapon);
        }

        // ── 出发事务 ─────────────────────────────────────────────────────────────

        public enum DepartureOutcome
        {
            Success = 0,
            Blocked = 1,
            NeedsInterruptConfirmation = 2,
            RolledBack = 3,
        }

        public readonly struct DepartureResult
        {
            public readonly DepartureOutcome Outcome;
            public readonly string[] Reasons;
            public readonly int[] InterruptibleLogicIds;

            public DepartureResult(DepartureOutcome outcome, string[] reasons, int[] interruptibleLogicIds)
            {
                Outcome = outcome;
                Reasons = reasons ?? Array.Empty<string>();
                InterruptibleLogicIds = interruptibleLogicIds ?? Array.Empty<int>();
            }

            public bool Success => Outcome == DepartureOutcome.Success;
        }

        /// <summary>
        /// 出发确认后中断名单里机器手上的工单（<see cref="TryDepart"/> 唯一调用，拆出来给自检直接驱动）：
        /// 施工单 → 只让出（FG3-LOG-02，FGR-BASE-020 / FG-GAP-063：货舱材料退回仓库、施工单回到待分配池由留守的机器接着干，不撤销玩家的虚影）；
        /// 其余工单 → 按玩家取消处理（资源退款、货舱落地，既有规则）。
        /// </summary>
        public static void InterruptWorkForDeparture(CampaignState state, IReadOnlyList<int> logicIds)
        {
            if (state == null || logicIds == null)
            {
                return;
            }
            foreach (int logicId in logicIds)
            {
                WorkOrderRecord order = HomeValleyWorkOrders.FindActiveOrderForMachine(state, logicId);
                if (order == null)
                {
                    continue;
                }
                if (order.Kind == WorkOrderKind.Build)
                {
                    HomeValleyWorkOrders.YieldToPool(state, logicId);
                    continue;
                }
                Vector2 dropPos = MachineRegistry.TryGetRecord(logicId, out MachineRecord busyRecord)
                    ? busyRecord.WorldPosition : Vector2.zero;
                HomeValleyWorkOrders.CancelOrder(state, order.WorkOrderId, dropPos);
            }
        }

        /// <summary>唯一出发事务入口。<paramref name="interruptConfirmed"/>＝false 且存在可中断在办工作时，
        /// 不做任何改动，返回 <see cref="DepartureOutcome.NeedsInterruptConfirmation"/> 连同将被中断的
        /// LogicId 列表，供 UI 弹确认框；玩家确认后调用方带 true 重新调用本方法。
        ///
        /// 事务步骤（严格按 STORY-EXECUTION-CARDS.md ER5-EXP-01 第2条顺序）：
        /// 冻结输入 → 中断已确认的在办工作单（"按 WorkOrder 规则交还/保留货物"＝复用
        /// <see cref="HomeValleyWorkOrders.CancelOrder"/> 既有的资源退款+货舱落地行为）→
        /// 自动安全存档（同时是"出发前档"）→ 出发快照（选中名单，用于日志/后续步骤）→
        /// FG8-EXP-02：开始行军（<see cref="ExpeditionMarchService.Begin"/>：成员留在星球上，沿层级寻路走向目的地锚点；
        /// 到达后才在步末的到达事务里载入远征地点，那一步另有自己的到达前档与回滚）→ 出发后存档 → 解冻。
        /// 任一步异常/失败（含行军开不起来）→ 从"出发前档"回滚（<see cref="CampaignRestoreOrchestrator.Restore"/>）+ 重新进入归还谷地，不解冻前不返回。
        /// 只有全部步骤成功才 <c>region.ExpeditionCount += 1</c>。</summary>
        public static DepartureResult TryDepart(IReadOnlyList<int> selectedLogicIds, bool interruptConfirmed, ExpeditionTarget? requested = null)
        {
            CampaignState precheckState = CampaignSession.Current;
            if (precheckState == null)
            {
                return new DepartureResult(DepartureOutcome.Blocked, new[] { "no-active-campaign" }, null);
            }

            ExpeditionTarget target = ResolveTarget(precheckState, requested);
            if (target == ExpeditionTarget.None)
            {
                return new DepartureResult(DepartureOutcome.Blocked, new[] { "region-locked" }, null);
            }
            // FG11-REG-01（FG-GAP-016）：别的远征队在外不再拦（多支同时在外）；同一个目的地同一时刻只派一支。
            if (ExpeditionMarchService.SiteTaken(precheckState, TargetSiteId(target)))
            {
                return new DepartureResult(DepartureOutcome.Blocked, new[] { "destination-busy" }, null);
            }

            RosterValidation validation = ValidateRoster(precheckState, selectedLogicIds);
            if (!validation.Success)
            {
                return new DepartureResult(DepartureOutcome.Blocked, validation.BlockingReasons, null);
            }

            // FG8-EXP-02：远征队要沿地形走到目的地锚点——锚点还在寻路校验中 / 根本走不到时不能出发（说明原因，不进事务）。
            string targetSiteId = TargetSiteId(target);
            ExpeditionSiteAnchors.EnsureResolved(precheckState);
            if (!ExpeditionSiteAnchors.IsResolved(precheckState, targetSiteId))
            {
                return new DepartureResult(DepartureOutcome.Blocked,
                    new[] { ExpeditionSiteAnchors.IsFailed(precheckState, targetSiteId) ? "destination-unreachable" : "destination-pending" }, null);
            }
            if (WorldSim.WorldSimulation.Home == null || !WorldSim.WorldSimulation.Home.IsLoaded)
            {
                return new DepartureResult(DepartureOutcome.Blocked, new[] { "home-not-loaded" }, null);
            }

            if (validation.BusyInterruptibleLogicIds.Length > 0 && !interruptConfirmed)
            {
                return new DepartureResult(DepartureOutcome.NeedsInterruptConfirmation, null,
                    validation.BusyInterruptibleLogicIds);
            }

            int activeSlot = CampaignSession.ActiveSlotIndex;
            InputRouter.SetModalUi(true);
            try
            {
                CampaignState state = CampaignSession.Current;

                // ── 中断已确认的在办工作（交还货物/退款，见 CancelOrder 类注释）──────────
                InterruptWorkForDeparture(state, validation.BusyInterruptibleLogicIds);

                // ── 自动安全存档＝出发前档（回滚基线）───────────────────────────────
                // FG15-SYS-02（DEBT-FG15SYS01-05）：游戏中走后台写盘（主线程只拍快照）；写盘失败在主线程回调里从内存快照中止出发（OnBaselineWritten）。
                string campaignId = state?.CampaignId;
                SaveResult saveResult = CampaignAutoSaveService.SaveAuto(SaveReason.ExpeditionDepartConfirm, true, null,
                    (r, snap) => OnBaselineWritten(activeSlot, campaignId, state, r, snap));
                if (!saveResult.Success)
                {
                    Log.Warning($"[ExpeditionDepartureService] 出发前自动存档未成功（{saveResult.Outcome} " +
                        $"{saveResult.Message}），中止出发，不切换区域。");
                    InputRouter.SetModalUi(false);
                    return new DepartureResult(DepartureOutcome.Blocked,
                        new[] { $"autosave-failed:{saveResult.Outcome}" }, null);
                }

                // ── 出发快照（本次事务的名单，供日志与后续步骤复用，不重新查询）─────────
                int[] manifest = selectedLogicIds.ToArray();

                // ── ER6-ADAPT-01：反制锁定必须在 StartFoundryOutpost（进而 Enter()→
                // EnsureEnemiesSeeded→ReconcileAdaptiveSupportEnemy）之前写入 RegionRecord.AdaptationId，
                // 否则本次进场时 Flanker/JammerSupport 的增援槽位还读不到刚锁定的值。RegionRecord 骨架
                // 记录在玩家第一次进入归还谷地时就已播种（见 HomeValleyController.Enter），此处必然能
                // Find 到，不需要再 EnsureRegionRecordSeeded 一次。────────────────────────
                if (target == ExpeditionTarget.FoundryOutpost)
                {
                    RegionRecord foundryPreLock = FoundryOutpostRegion.Find(state);
                    if (foundryPreLock != null)
                    {
                        EnemyAdaptationService.LockAdaptation(state, foundryPreLock);
                    }
                }

                // ── ER6-LOOP-01：出发时机的 CampaignPhase 前进（FirstExpedition/FoundryScouting）——
                // 与下方 OBJ 完成结算是两条独立触发线，见 CampaignObjectiveTracker.OnDeparted 类注释。
                CampaignObjectiveTracker.OnDeparted(state, target);

                // ── FG8-EXP-02：派遣 = 出发行军。家园**不退出**、继续运行；成员留在星球表面上，沿层级寻路走向目的地锚点，
                // 全部走到后才在步末的到达事务里载入远征地点（ExpeditionMarchService）。镜头不动（玩家想看就点“跟随远征队”）。
                // 行军开不起来（锚点 / 家园 / 成员状态在校验后变了）= 事务失败：抛出，整体回滚到出发前档。──
                if (!ExpeditionMarchService.Begin(state, targetSiteId, manifest, out string marchFailure))
                {
                    throw new InvalidOperationException("march-begin-failed:" + marchFailure);
                }
                RegionRecord regionAfter = target == ExpeditionTarget.FoundryOutpost ? FoundryOutpostRegion.Find(state) : FracturedCityRegion.Find(state);
                string targetLabel = target == ExpeditionTarget.FoundryOutpost ? GameText.Get("combat.site.foundry_outpost") : GameText.Get("world.site.silent_ruins.name");

                // ── 出发事务提交才增加 expeditionCount（与 FG8-EXP-01 同一时刻：中途被召回也算一次出击）──────────
                if (regionAfter != null)
                {
                    regionAfter.ExpeditionCount += 1;
                    // FG1-SIG-06：直控时长不再计入暴露（字段只为旧档兼容保留，恒 0）。
                    regionAfter.DirectControlAccumulatedSeconds = 0f;
                    // FG1-SIG-06（FGR-SIG-070，FG16“使用异派技术：每次远征 +2”）：远征队里有机器装着跨阵营蓝图时记一笔，
                    // 同一次远征（地点 + 第几次出发）只记一次。
                    CampaignExposureLedger.GrantAlienTechForExpedition(state, manifest, regionAfter.RegionId, regionAfter.ExpeditionCount);
                }

                // ── FG8-EXP-01：远征队记下这次派出的名单（只记名单，不改机器状态；随下面的出发后存档落盘）──
                ExpeditionTeamService.RememberMembers(state, manifest);

                // ── FG4-ECO-09：离家报告从出发成功的这一刻开始记（下面的出发后存档把它存进去）──────────────
                Economy.AwayReportService.Begin(state, regionAfter?.RegionId ?? targetSiteId, manifest);

                Log.Info($"[ExpeditionDepartureService] 出发成功：{manifest.Length} 台机器出发前往{targetLabel}（沿地形行军，到达后进入地点），" +
                    $"第 {regionAfter?.ExpeditionCount ?? -1} 次出击。");

                // 出发后确认存档：行军记录、成员的内核命令、ExpeditionCount 增量一起落盘（读档后行军接着走）。
                SaveResult postResult = CampaignAutoSaveService.SaveAuto(SaveReason.ExpeditionDepartConfirm);
                if (!postResult.Success)
                {
                    Log.Warning($"[ExpeditionDepartureService] 出发后确认存档未成功（{postResult.Outcome} " +
                        $"{postResult.Message}），expeditionCount 增量暂未落盘，下次自然存档点会补上。");
                }

                InputRouter.SetModalUi(false);
                // ER8-CONTENT-01 & DEBT-FG0UX01-12：出发事务提交成功的唯一出口，带上远征队当前位置（点击通知可定位）。
                Vector2 departPos = ExpeditionMarchService.TryTeamCenter(state, out Vector2 teamCenter, out _)
                    ? teamCenter
                    : (ExpeditionSiteAnchors.TryGet(state, targetSiteId, out Vector2 siteAnchor) ? siteAnchor : Signal.SignalUplinkService.CorePosition(state));
                Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.ExpeditionDepart, departPos, GameText.Format("camera.follow.group", selectedLogicIds.Count));
                // 第一次派遣的引导钩子（内容在 FG15-UX-04）：出发这一刻（行军前原先在载入地点时发）。
                GuidanceHooks.Raise(GuidanceHooks.WorldFirstDispatch);
                return new DepartureResult(DepartureOutcome.Success, null, null);
            }
            catch (Exception e)
            {
                Log.Error($"[ExpeditionDepartureService] 出发事务中途异常，回滚到出发前档：{e}");
                bool rolledBack = RollbackToPreDepartureSave(activeSlot);
                InputRouter.SetModalUi(false);
                return new DepartureResult(DepartureOutcome.RolledBack,
                    new[] { rolledBack ? $"transaction-failed-rolled-back:{e.Message}" : $"transaction-failed-rollback-also-failed:{e.Message}" },
                    null);
            }
        }

        /// <summary>复用 ER1-SAVE-02 的 <see cref="CampaignRestoreOrchestrator"/> 从刚写的"出发前档"
        /// 磁盘文件重新读回内存态，并把可能已经半激活的破碎都市/归还谷地控制器收拾回"归还谷地
        /// 激活中"的一致状态——不留一个两边都没激活或两边都激活的中间态。</summary>
        private static bool RollbackToPreDepartureSave(int slotIndex)
        {
            if (slotIndex < 0)
            {
                Log.Error("[ExpeditionDepartureService] 回滚失败：没有有效的存档槽位（从未成功存过出发前档）。");
                return false;
            }

            // FG0-ARCH-01：整个世界一起卸载（半载入的远征地点 + 一直在运行的家园），读回出发前档后重新载入家园。
            WorldSim.WorldSimulation.UnloadAll();

            RestoreResult restore = CampaignRestoreOrchestrator.Restore(slotIndex);
            if (!restore.Success)
            {
                Log.Error($"[ExpeditionDepartureService] 回滚失败：从出发前档重新读取未成功（{restore.FailedStep} " +
                    $"{restore.Message}）。战役会话可能处于不一致状态，建议玩家从主菜单重新读档。");
                return false;
            }

            EnterRestored(slotIndex, restore.State);
            Log.Info("[ExpeditionDepartureService] 已回滚到出发前档并重新进入归还谷地，未复制任何机器/货物/奖励。");
            return true;
        }

        /// <summary>FG15-SYS-02：出发前回滚基线后台写盘失败后中止的出发次数（自检读）。</summary>
        public static int AbortedAfterBaselineWriteFailure { get; private set; }

        /// <summary>
        /// FG15-SYS-02（DEBT-FG15SYS01-05，“写盘完成回调里判失败，失败照旧中止出发”）：出发前档在后台写盘失败——没有可回滚的基线，
        /// 按同步写时的结果处理：从内存快照（与写进文件的正文逐字相同）读回出发前的世界，提示“已取消出发”。还是这一局、这个槽位才处理（玩家已回主菜单 / 换档则不动）。
        /// </summary>
        private static void OnBaselineWritten(int slotIndex, string campaignId, CampaignState departed, SaveResult result, CampaignSaveService.SaveSnapshot snapshot)
        {
            CampaignState cur = CampaignSession.Current;
            // 修复轮 2（审查 P2）：还得是出发时那一份会话状态——玩家在回调前读了同一局同一槽位的档（会话换成读回的新对象）时不再用出发前快照覆盖
            if (result.Success || cur == null || !ReferenceEquals(cur, departed) || CampaignSession.ActiveSlotIndex != slotIndex || cur.CampaignId != campaignId)
            {
                return;
            }
            AbortedAfterBaselineWriteFailure++;
            Log.Warning($"[ExpeditionDepartureService] 出发前档后台写盘失败（{result.Outcome} {result.Message}），中止出发：从内存快照读回出发前的世界。");
            WorldSim.WorldSimulation.UnloadAll();
            RestoreResult restore = CampaignRestoreOrchestrator.RestoreSnapshot(slotIndex, snapshot);
            if (!restore.Success)
            {
                Log.Error($"[ExpeditionDepartureService] 中止出发失败：内存快照读回未成功（{restore.FailedStep} {restore.Message}）。建议从主菜单重新读档。");
                return;
            }
            EnterRestored(slotIndex, restore.State);
            Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.Failure, Signal.SignalUplinkService.CorePosition(restore.State),
                GameText.Get("exp.check.hard.autosave_failed"));
        }

        private static void EnterRestored(int slotIndex, CampaignState restored)
        {
            CampaignSession.Set(slotIndex, restored);
            GameLogic.Campaign.Signal.FirmwareLibrary.OnCampaignEntered(restored); // FG2-FW-05：与读档一致，补解锁图鉴
            GameLogic.Campaign.Env.HeritageService.OnCampaignEntered(restored); // FG8-EXP-04
            GameLogic.Narrative.NarrativeService.OnCampaignEntered(restored); // FG9-NAR-01：新游戏触发开场演出、待播演出接着播（已玩过的存档不补播）
            GameLogic.Campaign.Act1PacingService.OnCampaignEntered(restored); // FG9-ACT1-01：第一幕节奏台账（新游戏记 0:00；旧档按事实补记）
            GameRoot.ReenterHomeValley(); // FG8-EXP-02：回滚只发生在运行中的世界里，重进家园不做主菜单启动（与 ResumeHomeValley 同一段）
        }
    }
}
