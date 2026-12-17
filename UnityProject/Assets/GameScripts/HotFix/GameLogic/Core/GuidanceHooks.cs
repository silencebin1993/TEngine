using System;
using System.Collections.Generic;
using GameLogic.Settings;

namespace GameLogic.Core
{
    /// <summary>
    /// FG0-UX-01（FG00 B14）：引导钩子。新系统第一次出现时发出一个钩子事件（“首次打开通知中心”……）；
    /// 引导内容在 FG15-UX-04 实现：<see cref="GuidanceQueue"/> 订阅 <see cref="FirstRaised"/>，按文本键 guide.&lt;钩子&gt;.* 排队展示；
    /// <see cref="Known"/> 是“钩子 ↔ 引导内容”对照表的全集（FgGuidanceSelfCheck A 段：每个都有卡片或 none 理由，源码里 Raise 的都已登记）。
    /// 每个钩子对每个玩家只触发一次（记在本机设置 <see cref="GameSettings"/> 里，跨战役），重看走暂停菜单“引导与帮助”（不经过本类）。
    /// </summary>
    public static class GuidanceHooks
    {
        public const string NotificationCenterFirstOpen = "ui.notification_center.first_open";
        public const string KeyBindingsFirstOpen = "ui.key_bindings.first_open";
        public const string PauseMenuFirstOpen = "ui.pause_menu.first_open";
        public const string FirstUrgentNotification = "ui.notification.first_urgent";
        public const string FirstAutoPause = "ui.notification.first_auto_pause";
        public const string FirstReservedAction = "ui.input.first_reserved_action";
        /// <summary>FG0-ARCH-04：第一次打开建造模式 / 第一次放下建筑 / 第一次放置被拒（FG03 第 4 节“首次打开建造菜单”的引导钩子）。</summary>
        public const string BuildModeFirstOpen = "build.mode.first_open";
        public const string FirstPlacement = "build.placement.first";
        public const string FirstBlockedPlacement = "build.placement.first_blocked";
        /// <summary>FG0-ARCH-05：第一次看到“生成中”的占位地貌（镜头移到还没生成的区块；FG17 第 4 节）。</summary>
        public const string WorldFirstGenerating = "world.generating.first_seen";
        /// <summary>FG0-ARCH-01：第一次把镜头飞到另一个地点（家园 ↔ 远征 / 突袭；“整个世界同时运行”的首次体验）。</summary>
        public const string WorldFirstFocusSwitch = "world.focus.first_switch";
        /// <summary>FG0-ARCH-01：第一次派遣远征而家园继续运行（“派遣不再退出家园”的首次说明时机）。</summary>
        public const string WorldFirstDispatch = "world.dispatch.first";
        /// <summary>FG0-ARCH-01：第一次看到行进中的突袭（FG6-DEF-04 的预警引导会接在这里）。</summary>
        public const string WorldFirstRaidInTransit = "world.raid.first_in_transit";
        /// <summary>FG0-ARCH-02：第一次放下传送带（FG3-LOG-03 的“传送带怎么用”引导接在这里）。</summary>
        public const string LogisticsFirstBelt = "logistics.belt.first_placed";
        /// <summary>FG0-ARCH-02：第一次出现堵塞的传送带（FGR-LOG-025“下游满了就停下”的首次说明时机）。</summary>
        public const string LogisticsFirstBlocked = "logistics.belt.first_blocked";
        /// <summary>FG1-SIG-01：第一次打开信号核面板（引导内容在 FG15-UX-04：你是信号、固件放进槽位、只能在家园改）。</summary>
        public const string SignalCoreFirstOpen = "signal.core.first_open";
        /// <summary>FG1-SIG-02：第一次在电路编辑器里遇到接入口（标出接入口，或打开带接入口的蓝图）。引导内容在 FG15-UX-04：指向双态预览，“接入后会变成这样”。</summary>
        public const string CircuitUplinkFirstSeen = "circuit.uplink.first_seen";

        /// <summary>FG8-EXP-01：第一次打开派遣检查单（引导内容在 FG15-UX-04：硬约束拦得住、提醒可以无视、后果写在每一条后面）。</summary>
        public const string ExpeditionChecklistFirstOpen = "expedition.checklist.first_open";

        /// <summary>FG1-SIG-03：第一次接入一台机器（过渡完成、插入固件）。</summary>
        public const string SignalFirstUplink = "signal.uplink.first_commit";

        /// <summary>FG1-SIG-06：第一次带回加密固件（FG13 引导表“第一次拿到加密固件 → 解析台、裸跑”；内容在 FG15-UX-04）。</summary>
        public const string SignalFirstEncryptedFirmware = "signal.raw.first_encrypted";
        /// <summary>FG1-SIG-06：第一次打开暴露面板（引导内容在 FG15-UX-04：暴露从哪来、怎么降）。</summary>
        public const string ExposurePanelFirstOpen = "signal.exposure.first_open";

        /// <summary>FG1-SIG-07：第一次打开覆盖网络叠加层（引导内容在 FG15-UX-04：青色 / 红色圈的含义、中继要立在已连通的覆盖里）。</summary>
        public const string SignalCoverageFirstOverlay = "signal.coverage.first_overlay";
        /// <summary>FG1-SIG-07：第一次有机器走出信号覆盖（引导内容：覆盖外收不到命令、怎么铺中继）。</summary>
        public const string SignalCoverageFirstLeft = "signal.coverage.first_left";
        /// <summary>FG1-SIG-07：第一次有中继与核心断开（引导内容：断开处高亮、怎么接上）。</summary>
        public const string SignalRelayFirstCut = "signal.coverage.first_relay_cut";
        /// <summary>FG1-SIG-07：第一次远距离跳转（引导内容：过渡、冷却、跳回家园 / 上一台）。</summary>
        public const string SignalFirstFarJump = "signal.jump.first_far";
        /// <summary>FG1-VFX-01：第一次看到机器机身形变（引导内容：三类状态分别代表哪类固件、接入与离开都会切换）。</summary>
        public const string MorphFirstSeen = "firmware.morph.first_seen";
        /// <summary>FG1-HUD-01：第一次有机器进入安全模式（引导内容在 FG15-UX-04：盾形标记、只跑本地常规固件、怎么恢复；图鉴“安全模式”随之解锁）。</summary>
        public const string SafeModeFirstEnter = "signal.safe_mode.first_enter";
        /// <summary>FG2-FW-03：第一次看到单位头顶的状态标签图标（引导内容在 FG15-UX-04：标签是什么、悬停看名称 / 剩余时间 / 叠层）。</summary>
        public const string StatusTagFirstSeen = "firmware.status_tag.first_seen";
        /// <summary>FG2-FW-03：第一次打出一条已开放命名的具名反应（引导内容：两种标签凑在一起会反应、去图鉴查配方；首次慢放与图鉴解锁归 FG2-FW-04）。</summary>
        public const string ReactionFirstNamed = "firmware.reaction.first_named";
        /// <summary>FG2-FW-04：第一次打开反应记录面板（引导内容在 FG15-UX-04：日志怎么读、伤害归因的占比是什么、反应图鉴怎么解锁）。</summary>
        public const string ReactionLogFirstOpen = "firmware.reaction_log.first_open";
        /// <summary>FG2-FW-04：第一次打开统计面板（引导内容在 FG15-UX-04：伤害归因的累计与每场明细怎么读、只统计远征与突袭）。</summary>
        public const string StatsPanelFirstOpen = "stats.panel.first_open";
        /// <summary>FG4-ECO-01：第一次打开物资面板（引导内容在 FG15-UX-04：悬停看总库存 / 分布 / 净速率、在途不算库存、点图标看来源与用途；图鉴“物品、流体与数字资源”随之解锁）。</summary>
        public const string EconomyItemsFirstOpen = "economy.items.first_open";
        /// <summary>FG2-FW-05：第一次打开固件库（引导内容在 FG15-UX-04：筛选 / 比较怎么用、锁定防误拆、批量分解会先确认；图鉴“固件库”系统说明随之解锁）。</summary>
        public const string FirmwareLibraryFirstOpen = "firmware.library.first_open";
        /// <summary>FG2-E2E-01（FG-GAP-050）：第一次在解析台用技术数据复原一条固件（引导内容在 FG15-UX-04：复原的是刻录数据、之后去信号核刻印 / 蓝图里选用；图鉴“数据复原”系统说明随之解锁）。</summary>
        public const string FirmwareRestoreFirstDone = "firmware.restore.first_done";
        /// <summary>FG3-GEN-01：第一次打开战略地图（引导内容在 FG15-UX-04：连续缩放、筛选、点哪飞哪、右键加标记）。</summary>
        public const string StrategicMapFirstOpen = "world.map.first_open";
        /// <summary>FG3-GEN-01：第一次打开新游戏设置（引导内容在 FG15-UX-04：种子、世界设置各项的含义、分享短码）。</summary>
        public const string NewGameSetupFirstOpen = "world.newgame.first_open";
        /// <summary>FG3-GEN-01：第一次在战略地图上加玩家标记。</summary>
        public const string MapMarkerFirstAdded = "world.map.first_marker";
        /// <summary>FG3-LOG-01：第一次规划搬迁（FGR-LOG-008）。</summary>
        public const string BuildFirstRelocate = "build.relocate.first";
        /// <summary>FG3-LOG-01：第一次框选批量拆除（FGR-LOG-007）。</summary>
        public const string BuildFirstBatchDemolish = "build.demolish.first_batch";
        /// <summary>FG3-LOG-01：第一次把条目放进快捷栏（FGR-LOG-002）。</summary>
        public const string BuildFirstHotbar = "build.hotbar.first_assign";
        /// <summary>FG3-LOG-01：第一次拖拽铺设（两格以上，FGR-LOG-004）。</summary>
        public const string BuildFirstDrag = "build.drag.first";
        /// <summary>FG3-LOG-02：第一次放下施工虚影（建筑或传送带，FGR-LOG-006）。</summary>
        public const string BuildFirstGhost = "build.ghost.first";
        /// <summary>FG3-LOG-02：第一次有虚影在等材料（FGR-LOG-006“等待材料”）。</summary>
        public const string BuildFirstWaitingMaterials = "build.ghost.first_waiting";
        /// <summary>FG3-LOG-02：第一次出现“有施工单却没有劳动力”（FG04 负向“家园没有劳动力”）。</summary>
        public const string BuildFirstNoLabor = "build.labor.first_none";
        /// <summary>FG3-LOG-02：第一次打开施工队列。</summary>
        public const string BuildQueueFirstOpen = "build.queue.first_open";
        /// <summary>FG3-LOG-02：第一次“优先建造这一片” / 在队列里调整优先级。</summary>
        public const string BuildFirstPrioritize = "build.priority.first";
        /// <summary>FG3-LOG-03：第一次有传送带接上建筑的输入 / 输出口（引导内容：输入口的带朝着建筑、输出口的带背离建筑、仓库输出过滤在哪设）。</summary>
        public const string LogisticsFirstPortConnected = "logistics.port.first_connected";
        /// <summary>FG3-LOG-03：第一次打开建筑的端口面板。</summary>
        public const string LogisticsPortPanelFirstOpen = "logistics.port.first_open";
        /// <summary>FG3-LOG-03：第一次用清带工具（FGR-LOG-026）。</summary>
        public const string LogisticsFirstClear = "logistics.belt.first_cleared";
        /// <summary>FG3-LOG-03：第一次有传送带被摧毁（FGR-LOG-027：物品落地、原位置留虚影、在施工队列里重建）。</summary>
        public const string LogisticsFirstDestroyed = "logistics.belt.first_destroyed";
        /// <summary>FG3-LOG-04：第一次建成分流器（引导内容：一进两出、比例 / 优先口 / 过滤在哪设）。</summary>
        public const string LogisticsFirstSplitter = "logistics.splitter.first_placed";
        /// <summary>FG3-LOG-04：第一次建成合流器。</summary>
        public const string LogisticsFirstMerger = "logistics.merger.first_placed";
        /// <summary>FG3-LOG-04：第一次建成地下传送带（引导内容：从入口拖到出口、跨度按等级、同方向不能重叠）。</summary>
        public const string LogisticsFirstUnderground = "logistics.underground.first_placed";
        /// <summary>FG3-LOG-04：第一次有分流器停下（能出的口都满了 / 没有口收，FG03 第 5 节“分流器两个输出口都堵”）。</summary>
        public const string LogisticsSplitterFirstBlocked = "logistics.splitter.first_blocked";
        /// <summary>FG3-LOG-04：第一次打开节点面板（分流器 / 合流器 / 地下传送带的设置）。</summary>
        public const string LogisticsNodePanelFirstOpen = "logistics.node.first_panel_open";
        /// <summary>FG3-LOG-05：第一次建成管线件（管线 / 泵 / 储罐 / 阀门；引导内容：泵放在水源或油井上、一网一种流体、按最低等级限流）。</summary>
        public const string LogisticsFirstPipe = "logistics.pipe.first_placed";
        /// <summary>FG3-LOG-05：第一次因为“会把两种流体接在一起”被拒绝（FGR-LOG-040）。</summary>
        public const string LogisticsPipeFirstFluidConflict = "logistics.pipe.first_fluid_conflict";
        /// <summary>FG3-LOG-05：第一次有流体网络“有需求却没有供给”（FG03 卡片负向“网络供给为 0”）。</summary>
        public const string LogisticsPipeFirstNoSupply = "logistics.pipe.first_no_supply";
        /// <summary>FG3-LOG-05：第一次打开管线面板（网络读数、储罐模式、阀门、冲洗）。</summary>
        public const string LogisticsPipePanelFirstOpen = "logistics.pipe.first_panel_open";
        /// <summary>FG3-LOG-05：第一次冲洗网络（FGR-LOG-044）。</summary>
        public const string LogisticsPipeFirstFlush = "logistics.pipe.first_flush";
        /// <summary>FG3-LOG-06：第一次建成电塔（引导内容：覆盖半径、电塔之间自动相连、互不相连的是不同电网）。</summary>
        public const string PowerPoleFirstPlaced = "power.pole.first_placed";
        /// <summary>FG3-LOG-06（FG13“第一次遇到缺电：电塔、子网、优先级”）：第一次有建筑因为缺电停机。</summary>
        public const string PowerFirstBrownout = "power.first_brownout";
        /// <summary>FG3-LOG-06：第一次打开电网面板（曲线、优先级、关停）。</summary>
        public const string PowerPanelFirstOpen = "power.panel.first_open";
        /// <summary>FG3-LOG-06（FG03 第 5 节“电塔被摧毁，电网断成两段”）：第一次有电网断开。</summary>
        public const string PowerFirstSplit = "power.first_split";
        /// <summary>FG3-LOG-07：第一次框选复制（引导内容：框里的建筑、传送带、管线连同设置一起复制，Ctrl+V 粘贴、R 旋转、存进布局库）。</summary>
        public const string BuildFirstCopy = "build.plan.first_copy";
        /// <summary>FG3-LOG-07：第一次粘贴（引导内容：红叉的部分不会放、放下的是虚影、一步就能撤销）。</summary>
        public const string BuildFirstPaste = "build.plan.first_paste";
        /// <summary>FG3-LOG-07：第一次撤销（引导内容：已经建成的会生成拆除任务，不会瞬间消失；Ctrl+Y 重做）。</summary>
        public const string BuildFirstUndo = "build.plan.first_undo";
        /// <summary>FG3-LOG-07：第一次升级规划（引导内容：原地升级、只收差额、设置保留）。</summary>
        public const string BuildFirstUpgrade = "build.plan.first_upgrade";
        /// <summary>FG3-LOG-07：第一次用吸管（引导内容：选中同类，带上朝向和设置）。</summary>
        public const string BuildFirstEyedropper = "build.plan.first_eyedropper";
        /// <summary>FG3-LOG-07：第一次复制设置（引导内容：同类或都用电的建筑之间能复制）。</summary>
        public const string BuildFirstCopySettings = "build.plan.first_copy_settings";
        /// <summary>FG3-LOG-07：第一次把布局存进布局库（引导内容：布局库跨存档，换一局也能用）。</summary>
        public const string BuildFirstLayoutSaved = "build.plan.first_layout_saved";
        /// <summary>FG3-LOG-07：第一次打开布局库。</summary>
        public const string LayoutLibraryFirstOpen = "build.plan.library_first_open";
        /// <summary>FG3-LOG-08：第一次打开任何一种叠加层（引导内容在 FG15-UX-04：8 种叠加层各看什么、Alt+O 选择器、O 开关）。</summary>
        public const string OverlayFirstOpen = "logistics.overlay.first_open";
        /// <summary>FG3-LOG-08：第一次打开“为什么不工作”面板（引导内容：原因链从症状读到根源、点条目镜头跳过去）。</summary>
        public const string DiagnosisFirstOpen = "logistics.diagnosis.first_open";
        /// <summary>FG3-LOG-08（卡片“第一次出现堵塞时的引导”）：建筑的输出口第一次因为下游堵住推不出去（产线第一次“堵”在建筑上；
        /// 传送带自身第一次堵塞是 <see cref="LogisticsFirstBlocked"/>）。引导内容在 FG15-UX-04：打开堵塞叠加层 / “为什么不工作”面板追到根源。</summary>
        public const string LogisticsFirstOutputBlocked = "logistics.port.first_output_blocked";

        /// <summary>FG4-ECO-02：第一次放下采集建筑（回收站 / 提取钻）——引导内容在 FG15-UX-04：采集建筑只能放在资源点上、废墟有储量、震动；图鉴“采集建筑”随之解锁。</summary>
        public const string EconomyGatheringFirstPlaced = "economy.gathering.first_placed";
        /// <summary>FG4-ECO-02：第一次放下加工建筑（精炼炉 / 精炼塔 / 调配站 / 废液池）——引导内容：选配方、流体口接管线；图鉴“加工建筑”随之解锁。</summary>
        public const string EconomyProcessingFirstPlaced = "economy.processing.first_placed";
        /// <summary>FG4-ECO-02：第一次打开生产建筑的面板。</summary>
        public const string EconomyProductionPanelFirstOpen = "economy.production.panel_first_open";
        /// <summary>FG4-ECO-02（FG04 第 4 节“第一次看到缺料”）：生产建筑第一次缺料 / 缺流体——引导内容：看原因、接传送带 / 管线、“为什么不工作”追上游。</summary>
        public const string EconomyFirstStarved = "economy.production.first_starved";
        /// <summary>FG4-ECO-02（FG04 第 4 节“第一次看到副产品堵塞”）：副产品第一次无处可去——引导内容：废液池、回收站、分流器。</summary>
        public const string EconomyFirstByproductBlocked = "economy.production.first_byproduct_blocked";
        /// <summary>FG4-ECO-02：回收站脚下的废墟第一次拆完、变成可建空地。</summary>
        public const string EconomyRuinFirstDepleted = "economy.ruin.first_depleted";
        /// <summary>FG4-ECO-03：第一次放下制造建筑（零件工坊 / 电子组装台 / 组件工坊 / 固件刻录台）——引导内容：选配方、两种材料各走一个输入口；图鉴“制造建筑”随之解锁。</summary>
        public const string EconomyManufacturingFirstPlaced = "economy.manufacturing.first_placed";
        /// <summary>FG4-ECO-03：固件刻录台第一次刻出芯片（进固件库）。</summary>
        public const string EconomyBurnerFirstChip = "economy.burner.first_chip";
        /// <summary>FG4-ECO-03：装配站第一次完全用产线材料（没有废料代付）造出机器——图鉴“装配站”随之解锁。</summary>
        public const string EconomyAssemblyFirstLineMachine = "economy.assembly.first_line_machine";
        /// <summary>FG4-ECO-03：第一次用面板的“复制设置到同类建筑”。</summary>
        public const string EconomyFirstCopyToSameType = "economy.production.first_copy_same_type";
        /// <summary>FG4-ECO-04：第一次建成能源建筑（燃油发电机 / 太阳能阵列 / 储能站）——引导内容在 FG15-UX-04：燃油要接管线、按负荷出力；太阳能夜里不发电；储能站的充放电设置；图鉴“能源”随之解锁。</summary>
        public const string EnergyFirstBuilt = "energy.first_built";
        /// <summary>FG4-ECO-04（卡片负向“燃油耗尽”）：燃油发电机第一次烧空停机——引导内容：精炼塔出燃油、管线接燃油口、储能站兜底。</summary>
        public const string EnergyFirstFuelOut = "energy.first_fuel_out";
        /// <summary>FG4-ECO-04（卡片负向“储能站满或空”）：一个电网的储能第一次放空。</summary>
        public const string EnergyFirstStorageEmpty = "energy.first_storage_empty";

        /// <summary>FG4-ECO-05：第一次打开建筑通用面板（任何建筑）——图鉴“建筑：状态、面板、升级与维修”随之解锁。</summary>
        public const string BuildingPanelFirstOpen = "building.panel_first_open";
        /// <summary>FG4-ECO-05：第一次有建筑完成原地升级。</summary>
        public const string BuildingFirstUpgrade = "building.first_upgrade";
        /// <summary>FG4-ECO-05：第一次有建筑受损（耐久下降）——引导内容在 FG15-UX-04：维修件从零件工坊来、面板“维修”。</summary>
        public const string BuildingFirstDamaged = "building.first_damaged";

        /// <summary>FG4-ECO-11：第一次建成超控阵列（信号核第 3 槽解锁）——引导内容在 FG15-UX-04：关键材料从首领来、阵列要持续供电、断电时多出的槽失效；图鉴“超控阵列”随之解锁。</summary>
        public const string OverrideArrayFirstBuilt = "override_array.first_built";
        /// <summary>FG4-ECO-11：超控阵列第一次因为断电 / 未接入 / 禁用 / 被摧毁让多出的槽失效。</summary>
        public const string OverrideArrayFirstOffline = "override_array.first_offline";

        /// <summary>FG4-ECO-06：第一次打开常驻规则面板——图鉴“常驻规则”随之解锁。</summary>
        public const string RulesPanelFirstOpen = "rules.panel_first_open";
        /// <summary>FG4-ECO-06（卡片“第一次设置规则时的引导”）：第一次新建一条常驻规则。引导内容在 FG15-UX-04：规则只做你设定的事、优先级与冲突、实体上的“由规则 R3 触发”。</summary>
        public const string RulesFirstCreated = "rules.first_created";
        /// <summary>FG4-ECO-06：第一次有常驻规则真正触发（执行了动作）。</summary>
        public const string RulesFirstTriggered = "rules.first_triggered";
        /// <summary>FG4-ECO-06：第一次出现规则冲突（两条规则要控制同一座建筑 / 同一台机器）。</summary>
        public const string RulesFirstConflict = "rules.first_conflict";

        /// <summary>FG4-ECO-07：第一次打开机器名册——图鉴“机器名册与岗位”随之解锁。</summary>
        public const string RosterPanelFirstOpen = "roster.panel_first_open";
        /// <summary>FG4-ECO-07：第一次改机器岗位（名册行内 / 详情 / 批量）。引导内容在 FG15-UX-04：只有劳动岗接活、闲置什么都不做、远征中不能改。</summary>
        public const string RosterFirstRoleChange = "roster.first_role_change";
        /// <summary>FG4-ECO-07：第一次给机器改名。</summary>
        public const string RosterFirstRename = "roster.first_rename";

        /// <summary>FG4-ECO-08：第一次打开统计面板的生产页签——图鉴“生产统计与规划助手”随之解锁。</summary>
        public const string StatsProductionFirstOpen = "stats.production_first_open";
        /// <summary>FG4-ECO-08：第一次出现持续赤字警告（某物品消耗大于产出超过 eco.stats.deficit_minutes）。引导内容在 FG15-UX-04：看瓶颈、加上游建筑。</summary>
        public const string StatsFirstDeficit = "stats.first_deficit";
        /// <summary>FG4-ECO-08：第一次把物品固定到资源顶栏。</summary>
        public const string StatsFirstPin = "stats.first_pin";
        /// <summary>FG4-ECO-08：第一次用产线规划助手算出结果。引导内容在 FG15-UX-04：只计算不建造、一键固定为目标。</summary>
        public const string PlannerFirstPlan = "planner.first_plan";

        /// <summary>FG4-ECO-09：第一次打开离家报告（手动或自动）——图鉴“离家报告与家园告警”随之解锁。</summary>
        public const string AwayReportFirstOpen = "away.report_first_open";
        /// <summary>FG4-ECO-09：第一次在远征回来时自动打开离家报告。引导内容在 FG15-UX-04：点条目定位、可在设置里关掉自动打开。</summary>
        public const string AwayFirstAutoOpen = "away.first_auto_open";
        /// <summary>FG4-ECO-09：第一次出现“持续缺料 / 输出持续堵塞”告警。引导内容在 FG15-UX-04：看瓶颈、用分流器 / 回收站 / 废液池。</summary>
        public const string AlarmFirstFactoryJam = "alarm.first_factory_jam";
        /// <summary>FG4-ECO-09：第一次出现“机器重伤”告警。引导内容在 FG15-UX-04：送修、维修台。</summary>
        public const string AlarmFirstMachineWounded = "alarm.first_machine_wounded";
        /// <summary>FG4-ECO-10（FGR-ECO-070）：归还核心第一次应急打印搬运机——引导内容在 FG15-UX-04：让它去造回收站；图鉴“保底与死锁检测”随之解锁。</summary>
        public const string SoftlockFirstPrint = "economy.softlock.first_print";
        /// <summary>FG4-ECO-10（FGR-ECO-070）：第一次进入核心应急产废料（废料为 0 且没有能工作的回收站）。</summary>
        public const string SoftlockFirstCoreScrap = "economy.softlock.first_core_scrap";
        /// <summary>FG4-ECO-10（FGR-ECO-072）：第一次检测到传送带闭环卡死。</summary>
        public const string SoftlockFirstLoopStall = "economy.softlock.first_loop_stall";
        /// <summary>FG4-ECO-10（FGR-ECO-072）：第一次检测到施工 / 维修目标机器到不了。</summary>
        public const string SoftlockFirstUnreachable = "economy.softlock.first_unreachable";

        /// <summary>FG5-RND-01：第一次打开研发树（引导内容在 FG15-UX-04：分支、队列、悬停预览）。</summary>
        public const string ResearchTreeFirstOpen = "research.tree_first_open";
        /// <summary>FG5-RND-01：第一座仿真实验室建成（引导：技术数据 → 研究点；图鉴“仿真实验室与研究点”随之解锁）。</summary>
        public const string ResearchLabFirstBuilt = "research.lab_first_built";
        /// <summary>FG5-RND-01：第一次把节点加入研究队列。</summary>
        public const string ResearchFirstQueued = "research.first_queued";
        /// <summary>FG5-RND-01：第一次研究完成（引导：建造菜单里的“新”标记）。</summary>
        public const string ResearchFirstCompleted = "research.first_completed";
        /// <summary>FG5-RND-01：研究第一次因为技术数据耗尽 / 缺电 / 等关键材料暂停（引导：从哪里拿技术数据）。</summary>
        public const string ResearchFirstStalled = "research.first_stalled";
        /// <summary>FG5-RND-02（FG05 第 4 节）：第一次拿到敌方物品（未解析模块 / 加密固件 / 数据核心 / 残骸）——引导内容在 FG15-UX-04：把它送进解析台；
        /// 图鉴“解析台与敌方物品”随之解锁。</summary>
        public const string AnalysisFirstEnemyItem = "analysis.first_enemy_item";
        /// <summary>FG5-RND-03：第一座靶场建成（引导内容在 FG15-UX-04：投影、靶子、读数；图鉴“靶场与仿真投影”随之解锁）。</summary>
        public const string RangeFirstBuilt = "range.first_built";
        /// <summary>FG5-RND-03：第一次打开靶场面板。</summary>
        public const string RangeFirstOpen = "range.first_open";
        /// <summary>FG5-RND-03：第一次投影（测试开始）。</summary>
        public const string RangeFirstTest = "range.first_test";
        /// <summary>FG5-RND-03：第一次接入投影（引导：核心固件的接入态效果、静默夜断链）。</summary>
        public const string RangeFirstUplink = "range.first_uplink";
        /// <summary>FG5-RND-03：第一次手动选择两次测试对比。</summary>
        public const string RangeFirstCompare = "range.first_compare";
        /// <summary>FG5-RND-03：第一次从蓝图编辑器 / 固件库“送到靶场测试”。</summary>
        public const string RangeFirstSend = "range.first_send";
        /// <summary>FG5-RND-03：击败敌人第一次解锁新的阵营靶子。</summary>
        public const string RangeFirstTargetUnlocked = "range.first_target_unlocked";
        /// <summary>FG5-RND-04：第一座电路合成台建成（引导内容在 FG15-UX-04：模拟熔合、正式熔合；图鉴“电路合成台与熔合”随之解锁）。</summary>
        public const string FusionFirstBuilt = "fusion.first_built";
        /// <summary>FG5-RND-04：第一次打开电路合成台面板。</summary>
        public const string FusionFirstOpen = "fusion.first_open";
        /// <summary>FG5-RND-04：第一次模拟熔合。</summary>
        public const string FusionFirstSimulate = "fusion.first_simulate";
        /// <summary>FG5-RND-04：第一次发现熔合配方（引导：去固件刻录台量产）。</summary>
        public const string FusionFirstDiscovery = "fusion.first_discovery";
        /// <summary>FG5-RND-04（FG05 第 4 节“第一次拿到线索时，引导他去合成台”；FG13 引导清单“第一次拿到熔合线索：合成台、模拟熔合”）。</summary>
        public const string FusionFirstClue = "fusion.first_clue";
        /// <summary>FG5-RND-04：第一次打开配方书。</summary>
        public const string FusionFirstRecipeBook = "fusion.first_recipe_book";
        /// <summary>FG5-RND-05：第一座监听站建成（引导内容在 FG15-UX-04：情报面板、多座递减；图鉴“监听站与情报”随之解锁）。</summary>
        public const string IntelFirstBuilt = "intel.first_built";
        /// <summary>FG5-RND-05：第一次打开情报面板。</summary>
        public const string IntelFirstOpen = "intel.first_open";
        /// <summary>FG5-RND-05：第一次拿到情报（监听站破译或数据核心）。</summary>
        public const string IntelFirstIntel = "intel.first_intel";
        /// <summary>FG5-RND-05：第一次拿到突袭预报（引导：地图上的来袭方向箭头、时间窗口）。</summary>
        public const string IntelFirstRaidForecast = "intel.first_raid_forecast";
        /// <summary>FG5-RND-05：第一次有情报过时（引导：“已过时”是什么意思、何时会被替代）。</summary>
        public const string IntelFirstOutdated = "intel.first_outdated";
        /// <summary>FG5-RND-05：第一次因监听站全部失效而破译中断。</summary>
        public const string IntelFirstInterrupted = "intel.first_interrupted";
        /// <summary>FG5-RND-06：第一次回收黑匣子（家园阵亡直接回收 / 远征带回；引导内容在 FG15-UX-04：陈列馆、纪念墙）。</summary>
        public const string BlackBoxFirstRecovered = "blackbox.first_recovered";
        /// <summary>FG5-RND-06：第一次有黑匣子留在远征区域里（引导：派机器捡起、撤离带回；没带回下次还能再取）。</summary>
        public const string BlackBoxFirstLeftBehind = "blackbox.first_left_behind";
        /// <summary>FG5-RND-06：第一座黑匣子陈列馆建成。</summary>
        public const string BlackBoxFirstBuilt = "blackbox.first_built";
        /// <summary>FG5-RND-06：第一次打开陈列馆 / 纪念墙。</summary>
        public const string BlackBoxFirstOpen = "blackbox.first_open";
        /// <summary>FG5-RND-06：第一个黑匣子分析完成（技术数据入账）。</summary>
        public const string BlackBoxFirstAnalyzed = "blackbox.first_analyzed";

        /// <summary>FG6-DEF-01：第一座炮塔建成。</summary>
        public const string TurretFirstBuilt = "turret.first_built";

        /// <summary>FG6-DEF-01：第一次打开炮塔面板。</summary>
        public const string TurretFirstOpen = "turret.first_open";

        /// <summary>FG6-DEF-01：第一次改目标模式（FG13 第 7 节“第一次建炮塔：目标模式”）。</summary>
        public const string TurretFirstMode = "turret.first_mode";

        /// <summary>FG6-DEF-01：第一次接入炮塔。</summary>
        public const string TurretFirstUplink = "turret.first_uplink";

        /// <summary>FG6-DEF-01：第一次有炮塔因缺补给停火。</summary>
        public const string TurretFirstSupplyShort = "turret.first_supply_short";

        /// <summary>FG6-DEF-01：炮塔第一次击毁敌人。</summary>
        public const string TurretFirstKill = "turret.first_kill";

        /// <summary>FG6-DEF-02：第一座屏障建成。</summary>
        public const string DefenseBarrierFirstBuilt = "defense.barrier_first_built";

        /// <summary>FG6-DEF-02：第一座闸门建成。</summary>
        public const string DefenseGateFirstBuilt = "defense.gate_first_built";

        /// <summary>FG6-DEF-02：第一座护盾发生器建成。</summary>
        public const string DefenseShieldFirstBuilt = "defense.shield_first_built";

        /// <summary>FG6-DEF-02：护盾第一次过载。</summary>
        public const string DefenseShieldFirstOverload = "defense.shield_first_overload";

        /// <summary>FG6-DEF-02：第一座陷阱发射器建成。</summary>
        public const string DefenseTrapFirstBuilt = "defense.trap_first_built";

        /// <summary>FG6-DEF-02：陷阱发射器第一次因缺流体停止铺设。</summary>
        public const string DefenseTrapFirstSupplyShort = "defense.trap_first_supply_short";

        /// <summary>FG6-DEF-02：第一次打开防御建筑面板（护盾 / 陷阱）。</summary>
        public const string DefensePanelFirstOpen = "defense.panel_first_open";

        /// <summary>FG6-DEF-02：第一次在放置屏障时看到敌方路线预览。</summary>
        public const string DefenseRouteFirstPreview = "defense.route_first_preview";

        /// <summary>FG6-DEF-03：第一座维修无人机站建成。</summary>
        public const string DefenseRepairDroneFirstBuilt = "defense.repair_drone_first_built";

        /// <summary>FG6-DEF-03：维修无人机第一次修好一处。</summary>
        public const string DefenseRepairDroneFirstRepair = "defense.repair_drone_first_repair";

        /// <summary>FG6-DEF-03：第一次有维修无人机被击落。</summary>
        public const string DefenseRepairDroneFirstLost = "defense.repair_drone_first_lost";

        /// <summary>FG6-DEF-03：第一次给自动重建规则圈出重建区域。</summary>
        public const string RulesRebuildZoneFirstDrawn = "rules.rebuild_zone_first_drawn";

        /// <summary>FG6-DEF-03：自动重建第一次重建传送带 / 物流节点。</summary>
        public const string RulesRebuildFirstBelt = "rules.rebuild_first_belt";

        /// <summary>FG6-DEF-04：突袭导演第一次排定一波突袭。</summary>
        public const string RaidFirstPlanned = "raid.first_planned";

        /// <summary>FG6-DEF-04：第一次收到突袭预警（“怎么看预警”的引导在 FG15-UX-04）。</summary>
        public const string RaidFirstWarning = "raid.first_warning";

        /// <summary>FG6-DEF-04：第一次有突袭部队因为路程不够最短预警而在出发地集结。</summary>
        public const string RaidFirstAssembling = "raid.first_assembling";

        /// <summary>FG6-DEF-04：第一次有突袭部队到时间上限后撤退。</summary>
        public const string RaidFirstWithdrawn = "raid.first_withdrawn";

        /// <summary>FG6-DEF-04：第一次点预警条（镜头飞到预计抵达点）。</summary>
        public const string RaidWarningFirstClick = "raid.warning_first_click";

        /// <summary>FG6-LOG-10（FGR-LOG-046）：第一次有管线被击穿、漏出液洼。</summary>
        public const string LogisticsLeakFirst = "logistics.leak.first";

        /// <summary>FG6-LOG-10：第一次有液洼整片反应（燃油遇火成燃烧区；“连锁烧毁是有意设计”的引导在 FG15-UX-04）。</summary>
        public const string LogisticsLeakFirstReact = "logistics.leak.first_react";

        /// <summary>FG6-LOG-10：第一次有液洼在管线修好后消退干净。</summary>
        public const string LogisticsLeakFirstFaded = "logistics.leak.first_faded";

        /// <summary>FG6-DEF-05：第一次有突袭部队在家园展开成战斗单位（头顶职能图标、按职能选目标）。</summary>
        public const string SiegeFirstUnfold = "siege.first_unfold";

        /// <summary>FG6-DEF-05：第一次有敌人因为路被完全堵死而去拆最薄弱的那段墙。</summary>
        public const string SiegeFirstBreach = "siege.first_breach";

        /// <summary>FG6-DEF-05：第一次有攻城部队因为损失过大或到时间上限撤退。</summary>
        public const string SiegeFirstRetreat = "siege.first_retreat";

        /// <summary>FG6-DEF-05：第一次全歼一支突袭部队。</summary>
        public const string SiegeFirstDestroyed = "siege.first_destroyed";

        /// <summary>FG6-DEF-06：第一次有突袭部队到达（突袭 HUD 的剩余敌人 / 观战按钮第一次出现；“怎么观战、怎么修理”的引导在 FG15-UX-04）。</summary>
        public const string RaidHudFirstActive = "raid.hud_first_active";

        /// <summary>FG6-DEF-06：第一次开观战（2x / 3x，镜头跟着战斗）。</summary>
        public const string RaidFirstSpectate = "raid.first_spectate";

        /// <summary>FG6-DEF-06：第一次因突袭到达自动暂停（默认只对前 3 次突袭；怎么在设置里改的引导在 FG15-UX-04）。</summary>
        public const string RaidFirstAutoPause = "raid.first_auto_pause";

        /// <summary>FG6-DEF-06：第一次打开防御总览。</summary>
        public const string DefenseOverviewFirstOpen = "defense.overview_first_open";

        /// <summary>FG6-DEF-06：防御总览第一次找到薄弱点（沿预测路线 / 外围没有火力覆盖的区段）。</summary>
        public const string DefenseFirstWeakPoint = "defense.first_weak_point";

        /// <summary>FG6-DEF-06（FGR-DEF-043）：第一次给驻防机器设巡逻路线。</summary>
        public const string RosterFirstPatrol = "roster.first_patrol";

        /// <summary>FG6-DEF-07（FGR-DEF-041）：第一次在远征中收到家园遇袭的紧急通知（“跳回家园 / 留在远征队”两种选择的引导在 FG15-UX-04）。</summary>
        public const string RaidAwayFirstAlert = "raid.away_first_alert";

        /// <summary>FG6-DEF-07：第一次在远征中对家园遇袭做出选择（跳回家园或留在远征队）。</summary>
        public const string RaidAwayFirstChoice = "raid.away_first_choice";

        /// <summary>FG6-DEF-08（FGR-DEF-050）：第一次突袭结算（看结算、贡献与战利品的引导在 FG15-UX-04）。</summary>
        public const string RaidFirstResult = "raid.first_result";

        /// <summary>FG6-DEF-08：第一次打开突袭历史面板。</summary>
        public const string RaidResultFirstOpen = "raid.result_first_open";

        /// <summary>FG6-DEF-08（FGR-DEF-051）：第一次有敌人残骸落在战场上（残骸去向的引导）。</summary>
        public const string RaidFirstWreck = "raid.first_wreck";

        /// <summary>FG6-DEF-08（FGR-DEF-053）：第一次归还核心被突袭摧毁（失败页读自动存档的说明）。</summary>
        public const string RaidFirstCoreLost = "raid.first_core_lost";

        /// <summary>FG6-DEF-09（FGR-DEF-060）：第一次在游戏中打开难度面板（难度说明与中途修改的引导在 FG15-UX-04）。</summary>
        public const string DifficultyFirstOpen = "difficulty.first_open";

        /// <summary>FG6-DEF-09：第一次在游戏中途修改难度（修改记入存档、影响成就的说明）。</summary>
        public const string DifficultyFirstChanged = "difficulty.first_changed";

        /// <summary>FG12-EVT-01（FGR-EVT-004“第一次发生时附一段简短说明”）：本机第一次发生任何随机事件（事件导演；说明内容在 FG15-UX-04）。各事件另有 event_director.first.&lt;事件ID&gt;。</summary>
        public const string EventDirectorFirstEvent = "event_director.first_event";

        /// <summary>FG13-END-01：第一次放下返航工地。</summary>
        public const string MegaFirstSite = "mega.first_site";
        /// <summary>FG13-END-01：第一次完成一个巨构阶段。</summary>
        public const string MegaFirstStageDone = "mega.first_stage_done";
        /// <summary>FG13-END-06：第一次打开结局结算。</summary>
        public const string EndingFirstSettlement = "ending.first_settlement";
        /// <summary>FG14-SBX-01：第一次进入后日谈（结局后选择“继续”）。</summary>
        public const string PostgameFirstStart = "postgame.first_start";
        /// <summary>FG14-SBX-02：第一次开沙盒局（主菜单“沙盒模式”的“开始”）。</summary>
        public const string SandboxFirstStart = "sandbox.first_start";

        /// <summary>FG12-EVT-01：第一次打开事件历史面板。</summary>
        public const string EventDirectorHistoryFirstOpen = "event_director.history_first_open";

        /// <summary>FG12-EVT-02（FGR-EVT-011“第一次到达 50 时弹出说明”）：任何地点的震动值第一次到 50（说明内容在 FG15-UX-04）。</summary>
        public const string VibrationFirstOmen = "event_director.first_vibration_omen";

        /// <summary>FG7-ENV-01（FGR-ENV-003）：第一次入夜（夜里太阳能不发电、画面变暗但 UI 不变、夜间亮度下限设置的引导在 FG15-UX-04）。</summary>
        public const string EnvFirstNight = "env.first_night";

        /// <summary>FG7-ENV-01（FGR-ENV-002 / FGU-26）：第一次打开日历面板。</summary>
        public const string EnvCalendarFirstOpen = "env.calendar_first_open";

        /// <summary>FG7-ENV-02（FGR-ENV-015“第一次静默夜前给一次非阻塞的说明”）：第一次静默夜预警（会发生什么、要提前准备什么——引导内容在 FG15-UX-04）。</summary>
        public const string EnvFirstSilentWarning = "env.first_silent_warning";

        /// <summary>FG7-ENV-02：第一次静默夜开始（信号中断、远程命令不可用的说明）。</summary>
        public const string EnvFirstSilentNight = "env.first_silent_night";

        /// <summary>FG7-ENV-02（FGR-ENV-014）：第一次出现风暴残骸。</summary>
        public const string EnvFirstStormDebris = "env.first_storm_debris";

        /// <summary>FG7-ENV-03（FGR-ENV-021）：第一次天气预警。</summary>
        public const string EnvFirstWeatherWarning = "env.first_weather_warning";

        /// <summary>FG7-ENV-03（FGR-ENV-020；FG13 第一次天气 → 顶棚、净化）：第一次恶劣天气开始。</summary>
        public const string EnvFirstWeather = "env.first_weather";

        /// <summary>FG7-ENV-03（FGR-ENV-030）：第一次放下顶棚。</summary>
        public const string EnvFirstRoof = "env.first_roof";

        /// <summary>FG7-ENV-03（FGR-LOG-045）：第一次有管线结冰。</summary>
        public const string EnvFirstPipeFrozen = "env.first_pipe_frozen";

        /// <summary>FG7-ENV-04（FGR-ENV-040）：第一次看到污染（打开污染叠加层 / 建造被污染拦下）。</summary>
        public const string EnvFirstPollutionSeen = "env.first_pollution_seen";

        /// <summary>FG7-ENV-04（FGR-ENV-041）：第一次放下净化塔。</summary>
        public const string EnvFirstPurifier = "env.first_purifier";

        /// <summary>FG7-ENV-04（FGR-ENV-042）：第一次有格子被净化回 0 级（归还面积从 0 起涨）。</summary>
        public const string EnvFirstPurified = "env.first_purified";

        /// <summary>FG7-ENV-04（FGR-ENV-042）：第一次达成归还面积里程碑。</summary>
        public const string EnvFirstReturnMilestone = "env.first_return_milestone";

        /// <summary>FG7-ENV-04（FGR-ENV-043）：第一次遇到再污染。</summary>
        public const string EnvFirstRepollution = "env.first_repollution";

        /// <summary>FG7-ENV-05（FGR-ENV-051）：第一次发现遗迹点（被探索揭开）。</summary>
        public const string EnvFirstRelicFound = "env.first_relic_found";

        /// <summary>FG7-ENV-05（FGR-ENV-051）：第一次回收遗迹。</summary>
        public const string EnvFirstRelicRecovered = "env.first_relic_recovered";

        /// <summary>FG7-ENV-05（FGR-ENV-060）：第一次揭开危害区。</summary>
        public const string EnvFirstHazardSeen = "env.first_hazard_seen";

        /// <summary>FG7-ENV-05（FGR-ENV-050）：第一次因迷雾不能建造。</summary>
        public const string EnvFirstFogBlocked = "env.first_fog_blocked";

        /// <summary>FG8-GEN-02（FG17 第 4 节）：第一次进入阵营领地（名称提示出现）。</summary>
        public const string WorldFirstTerritoryEntered = "world.first_territory_entered";

        /// <summary>FG8-GEN-02（FGR-GEN-042）：第一次进入室内场地。</summary>
        public const string WorldFirstInteriorEntered = "world.first_interior_entered";

        /// <summary>FG8-GEN-02（FGR-GEN-023）：第一次发现资源缓存 / 旧终端。</summary>
        public const string WorldFirstPoiFound = "world.first_poi_found";

        /// <summary>FG8-GEN-02（卡片负向“室内入口被堵”）：第一次在室内入口保护范围里建造被拒。</summary>
        public const string WorldFirstEntranceBlocked = "world.first_entrance_blocked";

        /// <summary>FG8-EXP-03（FGR-EXP-022）：第一次摧毁阵营领地里的据点（控制度下降）。</summary>
        public const string WorldFirstOutpostDestroyed = "world.first_outpost_destroyed";

        /// <summary>FG8-EXP-03（FGR-EXP-022）：第一次有领地进入平定（首领被击败）。</summary>
        public const string WorldFirstTerritoryPacified = "world.first_territory_pacified";

        /// <summary>FG8-EXP-03（FGR-EXP-022）：第一次收复领地。</summary>
        public const string WorldFirstTerritoryReclaimed = "world.first_territory_reclaimed";

        /// <summary>FG8-EXP-03（FGR-EXP-022）：第一次在已收复的领地里出现精英残部。</summary>
        public const string WorldFirstEliteRemnant = "world.first_elite_remnant";

        /// <summary>FG8-EXP-03（卡片负向“在敌控领地里建设”）：第一次因为在敌控领地里有建筑而被据点骚扰。</summary>
        public const string WorldFirstTerritoryHarassed = "world.first_territory_harassed";

        // ── FG8-DROP-01：投送站与投送舱（FG13 第 207 行“第一次解锁投送：投送站、防空限制”；只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次建成投送站。</summary>
        public const string DropStationFirstBuilt = "drop.first_station_built";
        /// <summary>第一次打开投送站面板。</summary>
        public const string DropPanelFirstOpen = "drop.first_panel_open";
        /// <summary>第一次发射投送舱。</summary>
        public const string DropFirstLaunch = "drop.first_launch";
        /// <summary>第一次投送舱着陆（机器 / 货物落地）。</summary>
        public const string DropFirstLanded = "drop.first_landed";
        /// <summary>第一次呼叫回收。</summary>
        public const string DropFirstRecall = "drop.first_recall";
        /// <summary>第一次因为敌方防空覆盖被拒（防空限制）。</summary>
        public const string DropFirstAntiAirRejected = "drop.first_antiair_rejected";

        // ── FG8-OUT-01：前哨站与远程施工（FG13 第 207 行一类“第一次……”引导；只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次出现己方前哨站（离核心 300 格以外的建筑群）。</summary>
        public const string OutpostFirstFounded = "outpost.first_founded";
        /// <summary>第一次打开前哨站总览。</summary>
        public const string OutpostPanelFirstOpen = "outpost.first_panel_open";
        /// <summary>第一次给前哨站改名。</summary>
        public const string OutpostFirstRenamed = "outpost.first_renamed";
        /// <summary>第一次把机器设为前哨劳动（常驻某个前哨站）。</summary>
        public const string OutpostFirstLabor = "outpost.first_labor";
        /// <summary>第一次有施工包直接倒进施工现场。</summary>
        public const string OutpostFirstPack = "outpost.first_pack";
        /// <summary>第一次有前哨站被全部摧毁（不导致战役失败）。</summary>
        public const string OutpostFirstWiped = "outpost.first_wiped";

        // ── FG8-LOOT-01：物品协议与两种去向（只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次在野外拿到掉落（材料或敌方物品落地）。引导内容：协议图标怎么看、敌方加密物品送解析台；图鉴“物品协议与两种去向”随之解锁。</summary>
        public const string LootFirstFieldDrop = "loot.first_field_drop";
        /// <summary>第一次有敌方加密物品被拒绝直接使用（回收站退回 / 装配被拒）。引导内容：为什么不能用、去解析台。</summary>
        public const string LootFirstEncryptedRejected = "loot.first_encrypted_rejected";

        // ── FG8-LOOT-02：三选一与保底（只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次得到待分拣数据包。引导内容：数据包不在战斗中弹出、顶栏计数、回家园 / 战略暂停时分拣；图鉴“三选一数据包”随之解锁。</summary>
        public const string LootFirstPacket = "loot.first_packet";
        /// <summary>第一次分拣（选了一个候选）。引导内容：没选的转为技术数据、稀有度与保底、货舱占用。</summary>
        public const string LootFirstPick = "loot.first_pick";
        /// <summary>第一次有数据包因为携带的机器阵亡又没有同队机器而留在原地。引导内容：数据包永不消失、派机器去取回。</summary>
        public const string LootFirstPacketDropped = "loot.first_packet_dropped";

        // ── FG8-LOOT-03：货舱、自动拾取、阵亡掉落（只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次有机器货舱满了（自动拾取 / 转移 / 分拣因为放不下被拒，或装满）。引导内容：丢弃、在战略暂停中转移给队友、带搬运轮式 / 货舱结构模块。</summary>
        public const string LootFirstCargoFull = "loot.first_cargo_full";
        /// <summary>第一次自动拾取。引导内容：按物品开关（设置里）、关键材料与黑匣子始终拾取、家园附近交给搬运单。</summary>
        public const string LootFirstAutoPickup = "loot.first_auto_pickup";
        // FG8-EXP-04：人类遗产（找到 / 留在原地 / 入库 / 第一次打开核心保管库）。
        public const string HeritageFirstFound = "heritage.first_found";
        public const string HeritageFirstLeftBehind = "heritage.first_left_behind";
        public const string HeritageFirstDelivered = "heritage.first_delivered";
        public const string HeritageVaultFirstOpen = "heritage.vault_first_open";

        // ── FG9-NAR-01：叙事投放框架与资料库（FG11 FGR-NAR-001～003；只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次有资料收进资料库（引导内容：资料库在哪、怎么筛选、阅读不暂停）。</summary>
        public const string NarrativeFirstEntry = "narrative.first_entry";
        /// <summary>第一次打开资料库。</summary>
        public const string NarrativeLibraryFirstOpen = "narrative.library_first_open";
        /// <summary>第一次播放演出（引导内容：可以跳过，之后能在资料库重看）。</summary>
        public const string NarrativeFirstCutscene = "narrative.first_cutscene";
        /// <summary>第一次跳过演出。</summary>
        public const string NarrativeFirstSkip = "narrative.first_skip";
        /// <summary>第一次在资料库重看演出。</summary>
        public const string NarrativeFirstReplay = "narrative.first_replay";
        /// <summary>第一次在机器之间转移货物。</summary>
        public const string LootFirstCargoTransfer = "loot.first_cargo_transfer";
        /// <summary>第一次打开货舱面板。</summary>
        public const string LootFirstCargoOpen = "loot.first_cargo_open";

        // ── FG8-QST-01：任务系统与面板（只埋钩子，引导内容在 FG15-UX-04）──
        /// <summary>第一次出现新任务（主线 / 家园指引 / 接取支线）。引导内容：任务日志键、三栏、追踪栏。</summary>
        public const string QuestFirstNew = "quest.first_new";
        /// <summary>第一次把任务固定到追踪栏。引导内容：最多 3 个、地图标记、一键飞过去。</summary>
        public const string QuestFirstTrack = "quest.first_track";
        public const string QuestFirstComplete = "quest.first_complete";
        /// <summary>第一次有任务失败。引导内容：失败原因、主线可以重新开始。</summary>
        public const string QuestFirstFailed = "quest.first_failed";
        public const string QuestFirstLogOpen = "quest.first_log_open";
        /// <summary>第一次发现支线地点。引导内容：在任务日志里接取。</summary>
        public const string QuestFirstSideFound = "quest.first_side_found";
        /// <summary>第一次有护送货运车出现。引导内容：它是你的机器，开回家园或带仓库的前哨站，被毁则失败。</summary>
        public const string QuestFirstEscort = "quest.first_escort";
        public const string QuestFirstTimeWarning = "quest.first_time_warning";

        // ── FG9-ACT1-01：第一幕节奏台账（fg.TbActPacing.hookId；到达每个节奏点发一次，引导内容在 FG15-UX-04：每个新系统第一次出现时的提示）──
        public const string Act1PaceWake = "act1.pace.wake";
        public const string Act1PacePower = "act1.pace.power";
        public const string Act1PaceFirstMachine = "act1.pace.first_machine";
        public const string Act1PaceFirstExpedition = "act1.pace.first_expedition";
        public const string Act1PaceFirstUplink = "act1.pace.first_uplink";
        public const string Act1PaceBeltsOpen = "act1.pace.belts_open";
        public const string Act1PaceFirstTurret = "act1.pace.first_turret";
        public const string Act1PaceFirstRaid = "act1.pace.first_raid";
        public const string Act1PaceFirstSilentNight = "act1.pace.first_silent_night";
        public const string Act1PaceFoundryOuter = "act1.pace.foundry_outer";
        public const string Act1PaceSilentMind = "act1.pace.silent_mind";
        public const string Act1PaceOverrideT1 = "act1.pace.override_t1";
        public const string Act1PaceFoundryCore = "act1.pace.foundry_core";
        public const string Act1PaceAct1End = "act1.pace.act1_end";
        /// <summary>FG9-ACT1-01：第一次在远征地点里把一处领地驻军打光（引导：地点内容就是领地据点，控制度下降）。</summary>
        public const string SiteFirstGarrisonDestroyed = "site.first_garrison_destroyed";
        /// <summary>FG9-ACT1-01：第一次在地图上侦测到静默信号点（引导：真假未知，诱饵中继；监听站的反制预览会顺带甄别）。</summary>
        public const string SiteFirstContactSeen = "site.first_contact_seen";
        /// <summary>FG9-ACT1-01：第一次甄别出信号点的真假。</summary>
        public const string SiteFirstContactIdentified = "site.first_contact_identified";

        // ── FG10-FAC-01 / RAID-01 / BOSS-01：澄净阵营第一次遭遇（fgdata_clarity.py CLARITY_HOOKS；系统说明图鉴条目按它们解锁）──
        public const string ClarityFirstSpray = "clarity.first_spray";
        public const string ClarityFirstFreeze = "clarity.first_freeze";
        public const string ClarityFirstBurst = "clarity.first_burst";
        public const string ClarityFirstSlickIgnite = "clarity.first_slick_ignite";
        public const string ClarityFirstPivot = "clarity.first_pivot";
        public const string ClarityFirstSplit = "clarity.first_split";
        public const string ClarityFirstAcid = "clarity.first_acid";
        public const string ClarityFirstPoolWashed = "clarity.first_pool_washed";
        public const string ClarityFirstDrone = "clarity.first_drone";
        public const string ClarityFirstAir = "clarity.first_air";
        public const string ClarityFirstBoss = "clarity.first_boss";

        /// <summary>EMG1-UX-01（FG19 第 13 节 B01 / B14）：第一次在电路编辑器里看到非空的程序树（引导内容在 FG15-UX-04：槽序即程序序、容量逐代减半、继承与溢出怎么读）。</summary>
        public const string EmgFirstProgramTree = "emg_first_program_tree";

        /// <summary>EMG1-TRIG-01（FG19 FGR-EMG-034）：第一次有触发器放出子载荷（引导内容在 FG15-UX-04：触发事件、子弹药只执行自己节点、代际与份数）。</summary>
        public const string EmgFirstTrigger = "emg_first_trigger";

        /// <summary>EMG3-SQD-01（FG19 FGR-EMG-132 / 133）：第一次有中继转发或信号脉冲送达（引导内容在 FG15-UX-04：中继范围、白名单事件、只转发事件不转发程序、每秒上限、热量记执行方）。</summary>
        public const string EmgFirstRelay = "emg_first_relay";

        /// <summary>EMG4-HIJ-01（FG19 FGR-EMG-163）：第一次信号劫持成功（引导内容在 FG15-UX-04：入侵度、阵亡时重启、30 秒期满自毁、同时 2 台、精英首领抗性、占刷写带宽）。</summary>
        public const string EmgFirstHijack = "emg_first_hijack";

        /// <summary>EMG4-HIJ-02（FG19 FGR-EMG-165）：第一次有己方机器被夺控（引导内容在 FG15-UX-04：被夺控的机器攻击你、击倒只会瘫痪、对它发起接入 = 反向接入夺回）。</summary>
        public const string EmgFirstSeize = "emg_first_seize";

        /// <summary>EMG4-HIJ-02（FG19 FGR-EMG-165）：第一次信号核槽位被封锁（引导内容在 FG15-UX-04：被封槽按空槽重编、触发器下游回到上一层、解除立即恢复、冷却不重置）。</summary>
        public const string EmgFirstSlotBlock = "emg_first_slot_block";

        /// <summary>EMG2-MAT-01（FG19 FGR-EMG-080～083）：第一次出现物质斑块（引导内容在 FG15-UX-04：物质不分敌我、沾染、形状纹样怎么认、悬停看来源与后果）。</summary>
        public const string EmgFirstMatter = "emg_first_matter";

        /// <summary>EMG2-PHS-01（FG19 FGR-EMG-100～101）：第一次有单位进入相态（冻结 / 熔穿 / 麻痹 / 破甲 / 磁化 / 燃烧；引导内容在 FG15-UX-04：累积量与阈值、免疫窗、抗性、头顶图标怎么读）。</summary>
        public const string EmgFirstPhase = "emg_first_phase";

        /// <summary>EMG2-DISC-01（FG19 FGR-EMG-190）：第一次有新发现（具名交互 / 语法条目；引导内容在 FG15-UX-04：首次发现即进图鉴、因果链怎么看）。</summary>
        public const string EmgFirstDiscovery = "emg_first_discovery";

        /// <summary>本 Story 埋下的全部钩子（FG15-UX-04 的“钩子 ↔ 引导内容”对照表从这里取）。</summary>
        public static readonly IReadOnlyList<string> Known = new[]
        {
            NotificationCenterFirstOpen, KeyBindingsFirstOpen, PauseMenuFirstOpen,
            FirstUrgentNotification, FirstAutoPause, FirstReservedAction,
            BuildModeFirstOpen, FirstPlacement, FirstBlockedPlacement, ExpeditionChecklistFirstOpen,
            WorldFirstGenerating,
            WorldFirstFocusSwitch, WorldFirstDispatch, WorldFirstRaidInTransit,
            LogisticsFirstBelt, LogisticsFirstBlocked,
            SignalCoreFirstOpen, CircuitUplinkFirstSeen, EmgFirstMatter, EmgFirstPhase, EmgFirstDiscovery,
            SignalFirstUplink,
            SignalFirstEncryptedFirmware, ExposurePanelFirstOpen,
            SignalCoverageFirstOverlay, SignalCoverageFirstLeft, SignalRelayFirstCut, SignalFirstFarJump,
            MorphFirstSeen, SafeModeFirstEnter,
            StatusTagFirstSeen, ReactionFirstNamed,
            ReactionLogFirstOpen, StatsPanelFirstOpen, EconomyItemsFirstOpen,
            FirmwareLibraryFirstOpen,
            FirmwareRestoreFirstDone,
            StrategicMapFirstOpen, NewGameSetupFirstOpen, MapMarkerFirstAdded,
            BuildFirstRelocate, BuildFirstBatchDemolish, BuildFirstHotbar, BuildFirstDrag,
            BuildFirstGhost, BuildFirstWaitingMaterials, BuildFirstNoLabor, BuildQueueFirstOpen, BuildFirstPrioritize,
            LogisticsFirstPortConnected, LogisticsPortPanelFirstOpen, LogisticsFirstClear, LogisticsFirstDestroyed,
            LogisticsFirstSplitter, LogisticsFirstMerger, LogisticsFirstUnderground, LogisticsSplitterFirstBlocked, LogisticsNodePanelFirstOpen,
            LogisticsFirstPipe, LogisticsPipeFirstFluidConflict, LogisticsPipeFirstNoSupply, LogisticsPipePanelFirstOpen, LogisticsPipeFirstFlush,
            PowerPoleFirstPlaced, PowerFirstBrownout, PowerPanelFirstOpen, PowerFirstSplit,
            BuildFirstCopy, BuildFirstPaste, BuildFirstUndo, BuildFirstUpgrade, BuildFirstEyedropper, BuildFirstCopySettings, BuildFirstLayoutSaved, LayoutLibraryFirstOpen,
            OverlayFirstOpen, DiagnosisFirstOpen, LogisticsFirstOutputBlocked,
            EconomyGatheringFirstPlaced, EconomyProcessingFirstPlaced, EconomyProductionPanelFirstOpen, EconomyFirstStarved, EconomyFirstByproductBlocked,
            EconomyRuinFirstDepleted,
            EconomyManufacturingFirstPlaced, EconomyBurnerFirstChip, EconomyAssemblyFirstLineMachine, EconomyFirstCopyToSameType,
            EnergyFirstBuilt, EnergyFirstFuelOut, EnergyFirstStorageEmpty,
            BuildingPanelFirstOpen, BuildingFirstUpgrade, BuildingFirstDamaged,
            OverrideArrayFirstBuilt, OverrideArrayFirstOffline,
            RulesPanelFirstOpen, RulesFirstCreated, RulesFirstTriggered, RulesFirstConflict,
            RosterPanelFirstOpen, RosterFirstRoleChange, RosterFirstRename,
            StatsProductionFirstOpen, StatsFirstDeficit, StatsFirstPin, PlannerFirstPlan,
            AwayReportFirstOpen, AwayFirstAutoOpen, AlarmFirstFactoryJam, AlarmFirstMachineWounded,
            SoftlockFirstPrint, SoftlockFirstCoreScrap, SoftlockFirstLoopStall, SoftlockFirstUnreachable,
            ResearchTreeFirstOpen, ResearchLabFirstBuilt, ResearchFirstQueued, ResearchFirstCompleted, ResearchFirstStalled,
            AnalysisFirstEnemyItem,
            RangeFirstBuilt, RangeFirstOpen, RangeFirstTest, RangeFirstUplink, RangeFirstCompare, RangeFirstSend, RangeFirstTargetUnlocked,
            FusionFirstBuilt, FusionFirstOpen, FusionFirstSimulate, FusionFirstDiscovery, FusionFirstClue, FusionFirstRecipeBook,
            IntelFirstBuilt, IntelFirstOpen, IntelFirstIntel, IntelFirstRaidForecast, IntelFirstOutdated, IntelFirstInterrupted,
            BlackBoxFirstRecovered, BlackBoxFirstLeftBehind, BlackBoxFirstBuilt, BlackBoxFirstOpen, BlackBoxFirstAnalyzed,
            TurretFirstBuilt, TurretFirstOpen, TurretFirstMode, TurretFirstUplink, TurretFirstSupplyShort, TurretFirstKill,
            DefenseBarrierFirstBuilt, DefenseGateFirstBuilt, DefenseShieldFirstBuilt, DefenseShieldFirstOverload, DefenseTrapFirstBuilt, DefenseTrapFirstSupplyShort,
            DefensePanelFirstOpen, DefenseRouteFirstPreview,
            DefenseRepairDroneFirstBuilt, DefenseRepairDroneFirstRepair, DefenseRepairDroneFirstLost, RulesRebuildZoneFirstDrawn, RulesRebuildFirstBelt,
            RaidFirstPlanned, RaidFirstWarning, RaidFirstAssembling, RaidFirstWithdrawn, RaidWarningFirstClick,
            SiegeFirstUnfold, SiegeFirstBreach, SiegeFirstRetreat, SiegeFirstDestroyed,
            RaidHudFirstActive, RaidFirstSpectate, RaidFirstAutoPause, DefenseOverviewFirstOpen, DefenseFirstWeakPoint, RosterFirstPatrol,
            RaidAwayFirstAlert, RaidAwayFirstChoice,
            RaidFirstResult, RaidResultFirstOpen, RaidFirstWreck, RaidFirstCoreLost,
            DifficultyFirstOpen, DifficultyFirstChanged,
            LogisticsLeakFirst, LogisticsLeakFirstReact, LogisticsLeakFirstFaded,
            EnvFirstNight, EnvCalendarFirstOpen,
            EnvFirstSilentWarning, EnvFirstSilentNight, EnvFirstStormDebris,
            EnvFirstWeatherWarning, EnvFirstWeather, EnvFirstRoof, EnvFirstPipeFrozen,
            EnvFirstPollutionSeen, EnvFirstPurifier, EnvFirstPurified, EnvFirstReturnMilestone, EnvFirstRepollution,
            EnvFirstRelicFound, EnvFirstRelicRecovered, EnvFirstHazardSeen, EnvFirstFogBlocked,
            WorldFirstTerritoryEntered, WorldFirstInteriorEntered, WorldFirstPoiFound, WorldFirstEntranceBlocked,
            WorldFirstOutpostDestroyed, WorldFirstTerritoryPacified, WorldFirstTerritoryReclaimed, WorldFirstEliteRemnant, WorldFirstTerritoryHarassed,
            DropStationFirstBuilt, DropPanelFirstOpen, DropFirstLaunch, DropFirstLanded, DropFirstRecall, DropFirstAntiAirRejected,
            OutpostFirstFounded, OutpostPanelFirstOpen, OutpostFirstRenamed, OutpostFirstLabor, OutpostFirstPack, OutpostFirstWiped,
            LootFirstFieldDrop, LootFirstEncryptedRejected,
            LootFirstPacket, LootFirstPick, LootFirstPacketDropped,
            LootFirstCargoFull, LootFirstAutoPickup, LootFirstCargoTransfer, LootFirstCargoOpen,
            QuestFirstNew, QuestFirstTrack, QuestFirstComplete, QuestFirstFailed, QuestFirstLogOpen, QuestFirstSideFound, QuestFirstEscort, QuestFirstTimeWarning,
            HeritageFirstFound, HeritageFirstLeftBehind, HeritageFirstDelivered, HeritageVaultFirstOpen,
            NarrativeFirstEntry, NarrativeLibraryFirstOpen, NarrativeFirstCutscene, NarrativeFirstSkip, NarrativeFirstReplay,
            Act1PaceWake, Act1PacePower, Act1PaceFirstMachine, Act1PaceFirstExpedition, Act1PaceFirstUplink, Act1PaceBeltsOpen, Act1PaceFirstTurret,
            Act1PaceFirstRaid, Act1PaceFirstSilentNight, Act1PaceFoundryOuter, Act1PaceSilentMind, Act1PaceOverrideT1, Act1PaceFoundryCore, Act1PaceAct1End,
            SiteFirstGarrisonDestroyed, SiteFirstContactSeen, SiteFirstContactIdentified,
            ClarityFirstSpray, ClarityFirstFreeze, ClarityFirstBurst, ClarityFirstSlickIgnite, ClarityFirstPivot, ClarityFirstSplit,
            ClarityFirstAcid, ClarityFirstPoolWashed, ClarityFirstDrone, ClarityFirstAir, ClarityFirstBoss,
            EmgFirstProgramTree, EmgFirstTrigger, EmgFirstRelay, EmgFirstHijack, EmgFirstSeize, EmgFirstSlotBlock,
            // FG11-FAC-01 的超频钩子（fgdata_overclock.OVERCLOCK_HOOKS；FG11-REG-01 跑 FgUplinkHudSelfCheck 时发现漏登记，图鉴条目引用它们）。
            "overclock.first_shutdown", "overclock.first_vent", "overclock.first_melt", "overclock.first_burst",
            "overclock.first_mode", "overclock.first_mirror", "overclock.first_radiation", "overclock.first_aura",
            // FG11-BOSS-01 余烬主机（fgdata_overclock.OVERCLOCK_HOOKS；槽位封锁沿用 EmgFirstSlotBlock）。
            "ember.first_boss", "ember.first_meltdown",
            // FG12-EVT-01 事件导演（fgdata_eventdir.EVENTDIR_HOOKS；各事件的第一次由 fg.TbWorldEvent.hook 给出）。
            EventDirectorFirstEvent, EventDirectorHistoryFirstOpen,
            "event_director.first.worm", "event_director.first.signal_ghost", "event_director.first.orbital_drop",
            "event_director.first.decoy_terminal", "event_director.first.caravan",
            "event_director.first.faction_clash", "event_director.first.relic_awaken",
            VibrationFirstOmen, // FG12-EVT-02（fgdata_worm.WORM_HOOKS）
            MegaFirstSite, MegaFirstStageDone, // FG13-END-01（fgdata_megastructure.MEGA_HOOKS）
            EndingFirstSettlement, // FG13-END-06（fgdata_ending.ENDING_HOOKS）
            PostgameFirstStart, // FG14-SBX-01（fgdata_postgame.POSTGAME_HOOKS）
            SandboxFirstStart, // FG14-SBX-02（fgdata_sandbox.SANDBOX_HOOKS）
            // FG13-FAC-01 白潮（fgdata_fleet.FLEET_HOOKS；图鉴机制条目引用它们）。
            "fleet.first_encounter", "fleet.first_formation_broken", "fleet.first_inert", "fleet.first_strike_mark", "fleet.first_uplink_blocked",
            "fleet.first_pod", "fleet.first_shield_break",
            // FG15-UX-04 核对“没有遗漏的钩子”时补登：铸造厂 / 静默阵营的战斗反馈与首领钩子（FoundryCombatFeedback、FoundryOutpostCoreBoss、SlagHeatService、
            // SilentCombatFeedback、SilentMindBoss、EmNoiseService 早已在 Raise，但没登记进本表）。
            "foundry.first_salvo", "foundry.first_mine", "foundry.first_charge", "foundry.first_deploy", "foundry.first_slag",
            "foundry.first_antiair", "foundry.first_berserk",
            "silent.first_stealth", "silent.first_deflect", "silent.first_sever", "silent.first_noise", "silent.first_emitter_destroyed",
            "silent.first_silence", "silent.first_boss",
        };

        /// <summary>某钩子第一次触发时回调（参数为钩子 ID）。</summary>
        public static event Action<string> FirstRaised;

        /// <summary>FG9-ACT1-01：每一次触发都回调（第一幕节奏台账按“这个机制在本局发生过”记节奏点；钩子“第一次”是跨战役的本机记录，不能当本局事实）。</summary>
        public static event Action<string> Touched;

        public static string LastRaised { get; private set; }
        public static int RaisedCount { get; private set; }

        /// <summary>FG15-UX-01：引导开关关着时被拦下的次数（自检）。</summary>
        public static int SuppressedCount { get; private set; }

        /// <summary>FG1-HUD-01：每一次触发（不只第一次）都会调用——机制图鉴按“首次接触”解锁条目（FGR-UX-051），
        /// 图鉴文件被删除 / 换机器时，玩家下一次接触同一机制还能重新解锁，不依赖“钩子只广播一次”。</summary>
        public static int TouchCount { get; private set; }

        /// <summary>触发钩子。第一次返回 true 并广播；之后返回 false（不重复打扰）。无论第几次，都解锁以它为钩子的图鉴条目。</summary>
        public static bool Raise(string hookId)
        {
            if (string.IsNullOrEmpty(hookId))
            {
                return false;
            }
            TouchCount++;
            GameLogic.Progression.MechanicCodex.OnHook(hookId);
            Touched?.Invoke(hookId);
            if (GameSettings.HasSeenGuidanceHook(hookId))
            {
                return false;
            }
            if (!GameSettings.GuidanceEnabled)
            {
                SuppressedCount++;
                return false; // FG15-UX-01（FGR-SYS-020“引导开关”）：关着时不广播、也不记“已看过”，重新打开后第一次接触照样触发；图鉴解锁照常（上面已做）。
            }
            GameSettings.MarkGuidanceHookSeen(hookId);
            LastRaised = hookId;
            RaisedCount++;
            FirstRaised?.Invoke(hookId);
            return true;
        }
    }
}
