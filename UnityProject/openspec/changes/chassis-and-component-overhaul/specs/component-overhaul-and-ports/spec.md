## ADDED Requirements

### Requirement: 保留 32 个组件内部 ID 并重塑主武器顶置机制
系统 SHALL 严守 `FGR-EMG-210`，保留全部 32 个组件（16 基础 + 5 阵营 + 4 独特 + 7 结构）既有内部 ID 与解锁键不变，同时全面重塑 8 件鸡肋/违和主武器的显示名称、3D 顶置形态、投送参数及 FG19 端口读写声明（每件满足读 ≥1 写 ≥1 且含感知读与非纯数值写）：
- `comp_shovel` ➔ 斥力震波炮（`prop.mass sense ➔ fld.push spawn 3.5`，保留推残骸能力并重塑炮塔读法文本，废除“击退铲”）；
- `comp_orbit` ➔ 磁浮飞刃阵（`prop.magnetic sense ➔ 2.4m 外圈悬浮公转绞杀 + fld.magnet spawn`）；
- `comp_worm_drill` ➔ 震地裂岩炮（`ter.ground sense ➔ mat.dust emit` 粉尘云 + 高破甲）；
- `comp_ram` ➔ 热熔打桩臂（`prop.mass sense + evt.hit ➔ en.heat inject 30`）；
- `comp_claw` ➔ 磁力撕裂臂（`prop.magnetic sense + evt.kill ➔ fld.pull spawn + ent.wreck modify`）；
- `comp_pulser` ➔ 奇点内爆器（清零冲突 `knockback=0.8`，`prop.mass sense ➔ fld.vortex spawn 4.5`）；
- `comp_sprayer` ➔ 燃油迫击炮（`ter.ground sense + evt.hit ➔ mat.oil emit`），同步将 `comp_ring_sprinkler` 改为 `mat.water emit` 导电水幕；
- `comp_sentry` ➔ 电弧信标桩（`prop.conductive sense + evt.hit ➔ en.elec inject 1.0 + ent.post`）。

#### Scenario: 斥力震波炮生效且不与奇点内爆器互相静默吞掉
- **WHEN** 斥力震波炮装配于移动车体或固定基座并触发攻击
- **THEN** 产生的 `fld.push` 冲击波按配置参数正常生效并可推动残骸，不再被旧固定击退字段静默覆盖

#### Scenario: 重型火炮家族各自按配置表打出差异化伤害与射程
- **WHEN** 战斗系统从 `fg.TbCombatComponent` 构建 `comp_cannon`、`comp_brace_mortar`、`comp_heritage_howitzer` 武器实例
- **THEN** `CombatSite.MachineWeaponFrom` 读取配置表的 `Damage`、`Range` 与 `Cooldown`，不再强制覆写为固定常量 55

### Requirement: 功能与结构副槽走内核原生端口机制并清理 ID 硬编码盲区
功能组件（`func_dash` 相位推进器、`func_marker` 全息锁定吊舱、`func_spikes` 主动防御装甲裙）与结构模块（`struct_armor` 复合重甲、`struct_armor_skirt` 铸造偏转侧盾、`struct_fin` 过载液冷排、`struct_cargo` 磁吸货舱、`struct_relay` 折叠信号中继）MUST 由 `Main/Sim` 内核原生机制按端口属性与参数驱动，严禁往 `EmgProgramCompiler.AddInnate` 塞入死声明；热更层 `FieldLootService`、`LootPickCatalog` 与 `SignalCoverageService` 中按组件 ID 硬编码的分支 MUST 全部重构为查询静态 `EmgCatalog` 端口声明（并共用 `stageGate`）。

#### Scenario: 相位推进器在手操/移动/攻击下均可触发并防止穿墙
- **WHEN** 装配了相位推进器（`func_dash`）的合法移动车体通过 WASD 直控、移动指令或攻击指令触发冲刺
- **THEN** 单位可执行穿怪折跃冲刺（单次冲刺对同一目标仅结算一次碰撞），并在起点与终点瞬发内核震荡冲击，同时在步进检测中受阻挡地形限制不穿入 Solid 墙格

#### Scenario: 全息锁定吊舱、主动防御装甲裙与副槽结构模块真实生效
- **WHEN** 单位触发锁定扫描、受到远程射弹命中、受到任意方向攻击或热量达到过载阈值
- **THEN** `func_marker` 按 `param2=6m` 群体标记多个目标；`func_spikes` 对远程射弹/高伤同样引爆减伤并反击破片；`struct_armor` 提供真实 20% 全向减伤；`struct_armor_skirt` 实时随车体朝向更新正面偏转盾；`struct_fin` 在热量触顶时向脚下生成 `mat.coolant` 冷却液斑块（次拍生效）
