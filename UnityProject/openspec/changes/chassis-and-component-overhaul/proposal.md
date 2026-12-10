## Why

当前 0.2 正式版的玩家车体与组件体系在“3D 挂载合理性、战斗内差异化与机制爽感”三方面存在系统性脱节：
1. **3D 挂载逻辑冲突**：以推铲、旋刃环、掘进钻头为代表的近战组件被硬套在车顶圆形转塔法兰上在半空推/切空气，而全部现存底盘的车头均分布有斜坡能源核或破浪结构，强行挂载车头前挂件（冲刺撞角、铸造前盾）会直接糊死车头。
2. **底盘差异名存实亡**：`CombatSite.cs` 将战斗内速度（6）、耐久（100）与半径（0.9）全员写死为常量，导致履带严格支配轮式；多足仍带着轮子且与纯六足诉求相悖；船体停留在旧“开口登陆跳板门”设计且正式路径 `chs.water` 恒为 0；“维修悬浮 / 战斗履带 / 搬运轮式”等累赘命名限制了组件通用感与生图发挥。
3. **组件鸡肋与真 Bug 堆积**：推铲的 `fld.push` 场声明被旧 `knockback=1.0` 静默吞掉；冲刺器锁死在窄窗口、仅地面且只靠攻击触发；重炮家族 3 把武器伤害/射程/冷却被硬编码为 55 覆盖；标记器未读半径参数、反应装甲对远程 0 收益、重甲仅有重量无减伤、多处存在 FGR-EMG-013 硬编码 ID 盲区。

在 `chassis_legged` / `chassis_air` / `chassis_hull` 仍处于 `reserved=1`、且 `art_mount_data.json` 尚未冻结落盘的当前窗口期进行统一重构，能以最低返工成本建立“8+1 通用高辨识车体 + 零车头挂点 + 爽感 FG19 端口联动组件”的终极底座。

## What Changes

- **重构 8+1 通用车体矩阵并去修饰命名**：
  - 去掉车体名称前修饰词（`履带` / `轮式` / `悬浮` / `六足` / `飞行` / `巨像` / `掘进` / `船体` / `固定基座`），全员守 `FGR-EMG-210` 保留既有内部 ID 不断档。
  - **新增 `fg.TbChassis` 权威属性与权限表**，将移速、耐久、负载、货仓、质量、寻路类别与副槽权限从 `CombatSite.cs` / `ChassisCatalog.cs` 常量中解耦。
  - **保留并彻底重塑 `chassis_hull`（船体）**：废除开口跳板登陆艇造型，改造成“封闭锐利破浪舰首重装旗舰”，新增泵水直冷散热 ×2.5（实现高热武器水上无限火力）与深水/浅滩通行。
  - **重做 `chassis_legged` 为纯机械六足无轮**，侧挂与侧裙上移至背甲斜肩；新增 `chassis_colossus`（巨像：驻锄锚定+拍出固态掩体）与 `chassis_burrow`（掘进：潜地不可锁定+破土掀金属碎屑）；启用飞行 `chassis_air` 真 `IsAir` 空中短板与深水迫降漂回海岸兜底。
- **BREAKING — 寻路内核 `NavCell` 字节扩位（v2 → v3）**：
  - `Main/Sim/Nav` 每格通行数据从 `byte`（4 类别上限）升级为 `ushort`（8 类别上限，保留高 4 位代价 + 扩低 8 位类别阻挡掩码），同时容纳陆地、敌陆、两栖（悬浮）、攀爬（六足）、水路（船体）；同步设置首领房/世界边界为全类别阻挡高墙。
- **主/副组件全面换魂与 5 项存量 Bug 修复**：
  - 保留 32 个组件内部 ID 不改，彻底重塑 8 件鸡肋/违和主武器（斥力震波炮、磁浮飞刃阵、震地裂岩炮、热熔打桩臂、磁力撕裂臂、奇点内爆器、燃油迫击炮、电弧信标桩 + 水幕喷洒器），全部统一为合理的车顶 360° 回转法兰构型。
  - 重塑 3 件功能组件（相位推进器、全息锁定吊舱、主动防御装甲裙）与结构模块（复合重甲真减伤、铸造偏转侧盾随朝向转向、过载液冷排过热排冷却液），全部由 `Main/Sim` 内核原生机制执行，避免死指令膨胀并清零 `FieldLootService`/`LootPickCatalog`/`SignalCoverageService` 硬编码 ID 盲区。
  - 修复 `CombatSite.cs` 重型武器伤害/射程/冷却硬编码覆盖 Bug。
- **BREAKING — 3D 统一去车头挂点规范**：
  - 彻底删除 `skt_mod_front` 与车头中线 `skt_func`，车头留给内嵌导光窗能源核；侧挂 `skt_mod_l/_r` 与侧裙 `skt_func_l/_r` 实行“逻辑单槽、表现左右成对实例化”。

## Capabilities

### New Capabilities
- `chassis-matrix-and-nav`: 定义 `fg.TbChassis` 8+1 车体属性矩阵、8 类别 `NavCell` (`ushort`) 地形寻路、船体泵水直冷散热与浅滩通行、六足纯足攀爬防逃课、巨像驻锄与掘进潜地核心机制及存档段 22 兼容规则。
- `component-overhaul-and-ports`: 定义 32 个组件保留内部 ID 下的名称/参数/FG19 端口换魂规则、主武器顶置机制、副槽内核原生执行（冲刺/群体标记/远程破片/真减伤/偏转盾/过热液冷）及存量 Bug 与 ID 盲区清理规范。
- `no-nose-socket-topology`: 定义全车体零车头挂点（删除 `skt_mod_front` 与中线 `skt_func`）、成对侧挂镜像实例化、船体封闭舰首与六足斜肩挂点、飞行禁侧裙与固定基座内收等 3D 挂载及净空契约。

### Modified Capabilities
<!-- 当前 openspec/specs/ 尚无基线 spec，本次全量沉淀为 New Capabilities -->

## Impact

- **AOT 内核 (`GameScripts/Main/Sim/`)**：`NavTypes.cs`、`NavGrid.cs`、`NavKernel.cs`、`NavSearch.cs`（`byte -> ushort`, `FormatVersion` 2→3）；`CombatLogic.Chassis.cs`、`CombatTypes.cs`、`CombatData.cs`、`CombatKernel.Matter.cs`、`CombatLogic.Reading.cs`、`CombatLogic.Era.cs`、`CombatKernel.Emergence.cs`、`EmgProgramCompiler.cs`（`EmgTraitConst`/`EmgTraitRun` 扩充、稀疏潜地 `IsTargetableForFoe()`、步进防穿墙、重炮与副槽机制）。
- **热更逻辑 (`GameScripts/HotFix/GameLogic/`)**：`ChassisCatalog.cs`、`ComponentCatalog.cs`、`CombatSite.cs`、`EmgCatalog.cs`、`FieldLootService.cs`、`LootPickCatalog.cs`、`SignalCoverageService.cs`、`NavService.cs`、`SiteGen` / 远征锚点与深水迫降海岸兜底。
- **配置与自检 (`tools/cell_tables/`)**：新增 `fg.TbChassis`；更新 `fgdata_reading.py`、`fgdata_emg.py`、`check_luban.py`、LocText；同步更新 `FgEmergenceRuleAuditSelfCheck`、`FgEmgReservedChassisSelfCheck`、`FgChannelAdmissionSelfCheck`、`FgReadingMatrixSelfCheck`、`FgCombatComponentRosterSelfCheck`。
- **3D 管线与美术 (`production/design/art-rules/` & `Assets/GameRes/Art/Production~/`)**：`16-挂点与拆件规格.md`、`asset-naming.yaml`、`art_mech11.py`、`blender_assemble.py`、船体/六足/巨像/掘进及换魂组件概念图与烘焙资产。
