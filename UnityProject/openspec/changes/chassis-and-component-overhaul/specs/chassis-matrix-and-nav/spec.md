## ADDED Requirements

### Requirement: 8+1 通用车体数据表与战斗差异落地
系统 SHALL 新增配置表 `fg.TbChassis` 定义全部 8 款移动车体（履带 `chassis_track`、轮式 `chassis_wheel`、悬浮 `chassis_hover`、六足 `chassis_legged`、飞行 `chassis_air`、巨像 `chassis_colossus`、掘进 `chassis_burrow`、船体 `chassis_hull`）及固定基座（`chassis_fixed`），并移除车体显示名中的冗余前缀词。战斗系统 MUST 读取 `fg.TbChassis` 的 `combatSpeed`、`maxHp`、`simRadius`、`circuitLoad`、`cargoCap`、`mass`、`navClass`、`weaponSlotTier` 及副槽权限，严禁再使用战斗内硬编码常量覆盖底盘差异。

#### Scenario: 不同车体在战斗中展现真实移速与耐久差异
- **WHEN** 玩家分别部署轮式（`combatSpeed=7.8, maxHp=95`）与履带（`combatSpeed=5.0, maxHp=160`）进入同一战斗地点
- **THEN** 轮式单位实际移动速度高于履带且最大生命值为 95，履带最大生命值为 160

#### Scenario: 保留既有内部 ID 与前期节奏兼容
- **WHEN** 校准存档与前期节奏检测 `Act1PacingService`（校验 `erc_003`）执行
- **THEN** 所有既有车体内部 ID 与机型 ID 保持不变，既有蓝图与任务链正常解锁，不触发坏档或断链

### Requirement: 寻路内核扩充至 8 类别掩码并支撑水陆空攀爬分流
寻路内核 `Main/Sim/Nav` SHALL 将每格通行状态从 `byte`（4 类别）升级为 `ushort`（`MaxClasses=8` 低 8 位阻挡掩码 + 高位通行代价，`BlockAll=0xFF`，`FormatVersion=3` 兼容读取 v1/v2），以同时支撑：`ClassPlayer`（平地）、`ClassHostile`（敌陆）、`ClassAmphibious`（陆+浅水/酸沼）、`ClassClimb`（陆+低崖/断层）、`ClassNaval`（深水+浅水+沿岸 1~2 格潮间浅滩，禁内陆干地）；飞行车体走独立空中层无视地面格阻挡，战斗地点障碍与首领房边界 MUST 按类别生成以防高台逃课。

#### Scenario: 悬浮、六足、船体按各自寻路类别通行受限地形
- **WHEN** 战场存在浅水、深水与可攀爬断层，且首领房外墙为全类别阻挡（`BlockAll`）
- **THEN** 悬浮可通过浅水但被深水与断层阻挡；六足可翻越低崖断层但不可进入水域且无法翻越首领房外墙；船体可航行于深水、浅水与沿岸浅滩但不可驶入内陆干地

#### Scenario: 读取 v1/v2 旧寻路快照
- **WHEN** 系统加载 `FormatVersion` 为 1 或 2 的历史寻路快照
- **THEN** 内核按低 4 位兼容解包至新 `ushort` 格式且不抛出反序列化异常

### Requirement: 船体保留并重塑为深水泵水直冷旗舰
系统 SHALL 保留 `chassis_hull`（显示名“船体”），将其 `HullDraw` 机制绑定为：当船体处于 `chs.water` 水域时，启用船底泵水直冷使机体自然散热倍率提升至 `2.5x`，同时对自身及周围生成的 `mat.water` 与 `mat.coolant` 斑块提供 `1.5x` 规模增幅；船体在内陆干地不可通行，且在所处水域被注入 `en.elec` 时承受水域导电易伤。

#### Scenario: 船体在水域激活高热武器无限火力联动
- **WHEN** 船体在水域网格装配高发热武器（如 `comp_heat_repeater`）持续开火
- **THEN** 内核判定 `chs.water` 生效并应用 `2.5x` 散热倍率，显著延缓或抵消过热停火

### Requirement: 飞行真实空中标签与深水迫降海岸兜底
飞行车体 `chassis_air` SHALL 启用真实 `IsAir` 空中标签，仅允许装配轻型 `S` 级主武器与轻型侧挂（禁止装配顶后模块与侧裙功能件），近战格斗武器装于飞行车体时无法命中地面目标，且承受敌方防空加成；当飞行续航耗尽并在深水区域迫降时，其残骸与可回收物资 MUST 自动漂回最近的可通行海岸格。

#### Scenario: 飞行车体深水迫降不丢失物资
- **WHEN** 飞行车体在深水区因续航耗尽或击毁坠落
- **THEN** 其掉落残骸与黑匣子按 BFS 搜索并落位于最近的海岸可通行陆地/浅滩格，确保玩家部队可回收

### Requirement: 巨像驻锄与掘进潜地稀疏状态与安全判定
`chassis_colossus`（巨像，`BraceDeploy`）与 `chassis_burrow`（掘进，`Burrow`，新端口 `chs.buried=1005`）的核心运行时计时与状态 MUST 存放于稀疏结构 `EmgTraitRun`（段 22）及统一状态函数 `IsTargetableForFoe()` 中，严禁扩大 `EmgUnitState` 超出 108 字节或占用已满的 32 位 `CombatUnitFlags`。巨像静止 ≥2 秒自动展开驻锄锚定（免疫击退与力场拉扯，同步更新 `Entity` 与 `Reading` 两处锚定判定）并在身前两侧拍出两块受家园堵路检查约束的固态掩体；掘进在移动潜地期间对敌不可锁定（但友方维修束仍可锁定，且不免范围 AOE、禁入水面/冰面/熔坑、潜速不超过履带），停下破土写入 `en.kinetic` 与 `mat.debris emit`。

#### Scenario: 掘进潜地被敌方夺控释放或复活后状态不泄露
- **WHEN** 处于潜地状态的掘进车体在移动中遭遇夺控逻辑或状态刷新
- **THEN** 敌方索敌判定统一调用 `IsTargetableForFoe()` 仍保持不可锁定，而友方治疗组件仍可正常定位目标
