## 1. 前置工程底座：寻路内核扩位与 `fg.TbChassis` 真属性表

- [x] 1.1 在 `Main/Sim/Nav/`（`NavTypes.cs`, `NavGrid.cs`, `NavKernel.cs`, `NavSearch.cs`）将格子通行单元从 `byte`（4 类别）升级为 `ushort`（`MaxClasses=8`, `BlockAll=0xFF`），将 `NavConst.FormatVersion` 升至 3 并补齐 v1/v2 兼容反序列化分支。
- [x] 1.2 在 `HotFix/GameLogic/Campaign/Nav/NavService.cs` 与 `SiteGen` 地形生成中映射 5 大移动类别（`ClassPlayer`, `ClassHostile`, `ClassAmphibious`, `ClassClimb`, `ClassNaval`），并将首领房与世界边界设置为全类别阻挡（`BlockAll`）高墙。
- [x] 1.3 在 `tools/cell_tables/` 新增 `fg.TbChassis` 表与 Luban schema，定义 8+1 车体的 `combatSpeed` / `maxHp` / `simRadius` / `circuitLoad` / `cargoCap` / `mass` / `navClass` / `weaponSlotTier` / 副槽权限与干净中文名，并生成配置代码。
- [x] 1.4 改造 `HotFix/GameLogic/Campaign/Content/ChassisCatalog.cs`、`BlueprintCircuitBoard.cs` 与 `CombatSite.cs`（清除 `L600-601` 常量覆盖），使战斗与远征统一消费 `fg.TbChassis`。

## 2. 存量真 Bug 修复与 `FGR-EMG-013` 盲区清理

- [x] 2.1 修复 `CombatSite.cs:2128-2133` 对 `subtype.heavy` 强制写死 `Damage=55` / `Range` / `Cooldown` 的覆盖逻辑，改读配置表 `fg.TbCombatComponent`。
- [x] 2.2 在 `CombatLogic.Reading.cs:153`（`DeliverInstant`）与 `CombatSite.cs:2160` 读取 `param2` 范围半径，实装 `func_marker`（全息锁定吊舱）6 米群体标记，并处理好 `CombatKernel.cs:4131` 序列化门控。
- [x] 2.3 修复 `struct_armor` 仅加重量不减伤问题（接入 `CombatData.cs:650` 全向 20% 减伤），并在内核移动步实时更新 `struct_armor_skirt` 的 `ArmorFacing` 跟随车体朝向。
- [x] 2.4 将 `FieldLootService.cs:504`、`LootPickCatalog.cs:158`、`SignalCoverageService.cs:558,572` 的硬编码 ID 判断替换为静态 `EmgCatalog` 端口查询（共享 `stageGate`），并增加 3 槽零 GC 重载消除热路径 `new HashSet` 分配。

## 3. 8+1 车体新机制实现（AOT `Main/Sim` 与水陆空兜底）

- [x] 3.1 实现悬浮（`HoverFloat` 进 `HasRun`）：移动中感知脚下流体并向两侧推开清出安全通道，同时支持悬浮在水面正常开火。
- [x] 3.2 激活纯六足（`LeggedStomp`）与飞行（`AirDrop` 真 `IsAir`）：启用六足攀爬与踏步粉尘/碎冰；启用飞行防空易伤、近战禁打地面及深水迫降残骸漂回最近海岸格兜底。
- [x] 3.3 保留并重塑船体（`HullDraw`）：实现 `chs.water` 下泵水直冷散热 `×2.5`、水域及水/冷却液斑块 `1.5x` 规模增幅、以及水域导电易伤规则。
- [x] 3.4 在 `EmgTraitConst` / `EmgTraitRun`（段 22）原子扩充 `BraceDeploy`（巨像）与 `Burrow`（掘进，新端口 `chs.buried=1005`）：放宽段 22 `HasRun`/`Flags` 掩码校验、更新 `Entity.cs:590` & `Reading.cs:791` 双锚定判定、实现 `IsTargetableForFoe()` 封装并同步 `EmgProgramCompiler.cs:293,896` 与 `ChsBitOfPort`。

## 4. 组件体系换魂与副槽内核原生机制（原子更新防自检互锁）

- [x] 4.1 在 `fgdata_reading.py`、`fgdata_emg.py`、`check_luban.py` 与 LocText 中原子更新 8 件换魂主武器（`comp_shovel`、`comp_orbit`、`comp_worm_drill`、`comp_ram`、`comp_claw`、`comp_pulser`、`comp_sprayer`、`comp_sentry` 及 `comp_ring_sprinkler`）的显示名、投送参数与 FG19 端口读写声明（保持 `FGR-EMG-210` 内部 ID 不变）。
- [x] 4.2 改造 `CombatLogic.Chassis.cs` `StepDash`（`func_dash` 相位推进器）：支持 WASD/移动/攻击随时触发、去 `ChsGround` 限制、单次穿怪限撞 1 次且保留格网墙体阻挡防穿墙、起点/终点瞬发内核震波，飞行与固定基座禁用。
- [x] 4.3 扩展 `CombatLogic.Era.cs`（`func_spikes` 主动防御装甲裙）支持远程射弹/高伤引爆反击破片；在 `Main/Sim` 实现 `struct_fin`（过载液冷排）过热触顶自动向脚下排放 `mat.coolant`（次拍生效），清理 `AddInnate` 之外无效的副槽死声明。
- [x] 4.4 同步更新受影响的自检与校验（`FgEmergenceRuleAuditSelfCheck`、`FgEmgReservedChassisSelfCheck`、`FgChannelAdmissionSelfCheck`、`FgReadingMatrixSelfCheck` 基线迁移、`FgCombatComponentRosterSelfCheck`、`fgdata_emg.py:1458` 正则）。

## 5. 3D 去车头挂点规范重塑与全量验收

- [x] 5.1 更新 `16-挂点与拆件规格.md`、`asset-naming.yaml`、`art_mech11.py`、`blender_assemble.py`，永久移除 `skt_mod_front` 与中线 `skt_func`，定义成对侧挂镜像实例化规则及 8+1 车体挂点/净空契约。
- [ ] 5.2 重出与重烘受影响概念图及 3D 模型（封闭破浪舰首船体、纯六足无轮背甲斜肩、巨像、掘进、8 件换魂顶置主武器及去车头功能/结构模块）。（重出清单与英文提示词队列 [art-rework-queue.md](art-rework-queue.md) 已就绪，按规则待用户自控出图与 3D 重烘）
- [x] 5.3 执行全链路验证门禁：`python check_luban.py`、`check-build.sh`、`static_audit.py`、`FgEmergenceKernelSelfCheck`、`FgEmgChassisSelfCheck`、`EMG1-FUZZ-01` 与 `unity-play-smoke.sh` 冒烟通关。
