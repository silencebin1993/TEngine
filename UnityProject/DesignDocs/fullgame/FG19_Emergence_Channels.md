# FG19 涌现通道 · 需求规格（主文档）

> 版本：0.2
> 状态：生效（2026-10-27，第 4 步执行完毕）· 2026-10-23 用户已同意方向
> 需求前缀：`FGR-EMG`；测试前缀：`FGT-EMG`；旅程前缀：`FGJ-EMG`；决策记录：ADR-EMG-001。
> 里程碑：Epic FG-EMG，插在 FG-M11 之前，分四阶段：1 地基 → 2 世界 → 3 编成 → 4 长线（第 12 节）。
> 来源提案：[DESIGN.md](../../../../production/design/build-variety-theme-fit/DESIGN.md)（A～F 全部同意；第 6 节为落地时间表）。事实底稿：[research/](../../../../production/design/build-variety-theme-fit/research/) 下 01～07。提案里与底稿冲突的技术前提，以底稿为准（FGR-EMG-004）。
> 附录（同目录，同事并行编写，必须遵守本文第 2 节的字段与 ID 规则）：FG19A 固件与部件通道映射（文件名以 `FG19A_` 开头）；FG19B 物质与反应表（文件名以 `FG19B_` 开头）。
> 契约：[FG00](FG00_Completeness_Addendum.md)、[00 契约](../detailed/00_Implementation_Completeness_Contract.md)。上游：[ProjectA_GDD.md](../ProjectA_GDD.md) §2、§4.2、§5；[FG01](FG01_Signal_Uplink.md) §3.2～3.4；[FG02](FG02_Firmware_Reactions_Morph.md)。

---

## 0. 读法与约定

### 0.1 路径简写

| 简写 | 实际路径（相对 `F:/Project/BinGames/`） |
|---|---|
| `GL/` | `TEngine/UnityProject/Assets/GameScripts/HotFix/GameLogic/` |
| `Sim/` | `TEngine/UnityProject/Assets/GameScripts/Main/Sim/`（AOT，Burst，程序集 `BinGames.Sim`） |
| `tools/` | `tools/cell_tables/`（Luban 数据源，Python） |
| `origin:` | 云端 `origin/projecta/0.2-fullgame` 版本（本机 M9 完成前未合并，行号会偏移，按符号找） |

行号均为本机 TEngine `37d6ee21` 版本（底稿口径）。

### 0.2 术语（本文与 FG19A / FG19B 统一使用）

| 术语 | 含义 |
|---|---|
| 通道族 | 第 2.3 节的 13 个涌现通道（语法、元程序、事件……节拍） |
| 端口 | 通道族里一个可被读或写的具体量，ID 形如 `mat.oil`、`evt.hit`（第 2.4～2.8 节命名总表） |
| 声明 | 一条“某内容读 / 写某端口”的表行（`fg.TbChannelDecl`）。固件、作战组件、结构模块、底盘特性、敌方单位都用同一种声明 |
| 指令 | 程序里的一条固件（混合固件展开为 2 条，FGR-EMG-044） |
| 程序 | 一把武器编译出的有序指令序列（FGR-EMG-030） |
| 载荷 / 节点 | 程序树里的一个节点 = 一种会被发射、会命中、会结束的东西（弹体、挥击、无人机子弹、力场脉冲、落区、子弹药） |
| 代 | 节点深度：根载荷 0 代，触发器放出的子载荷 1 代，再下一级 2 代；最多 2 代 |
| 斑块 | 物质层的承载单位：一块有物质、份量、温度、电荷、相态的圆形区域（FGR-EMG-081） |
| 交互 | 任意一条通道规则（端口 × 端口）真正结算一次 |
| 具名反应 | 有玩家可见名称、进图鉴的交互规则；沿用现有 `reaction_*` ID |
| 战斗事件总线 | 本文通道 3，内核里的事件队列；**不是** FG10 的“事件导演”（FGR-EMG-068） |

---

## 1. 目的、口径与取代清单

**FGR-EMG-001 总目标与口径**
- 总目标：固件组合的数量与意外感超过《魔法工艺》《Noita》《泰拉瑞亚》，让玩家一直想拿新固件、新部件来试。
- 衡量口径不是“有多少种”，而是“意外，但看得懂为什么”：每个效果都能追溯到哪台机器、哪条固件、哪条通道规则（第 8 节）。
- 核心原则：每条固件只管自己的功能，只声明读、写哪些端口，不认识其他固件。组合效果由端口交汇自然产生。联动规则只允许写在“端口 × 端口”之间（物质 × 物质、事件 × 物质、属性 × 场……），禁止按固件 ID 写两两特例（沿用并强化 `FG02:60-62`）。
- 题材：风格化硬表面 · 工业废土。玩家是信号 / 程序，只带固件；“把程序刷写进弹药与无人机”是核心包装。玩家可见文本禁用细胞、器官、基因、孢子、菌丝等生物词（FGR-EMG-232）。
- 数值不叠加：固件价值来自机制而非加数（FGR-EMG-017）；重复获得的实体部件 = 多一台车能装（FGR-EMG-193），不做 Mk 等级、不做同名堆叠。
- 代价代替禁止：允许破格组合，用热量、弹载容量（逐代减半 4→2→1）、刷写带宽作代价（FGR-EMG-016）；超模组合记入图鉴当奖励（FGR-EMG-194）。

**FGR-EMG-002 与 GDD 支柱的关系**
- P2 信号接入（`ProjectA_GDD.md:92`）：“接入必须改变行为，不能只加数值；禁止给玩家隐藏伤害倍率”。本文是 P2 的落地手段：
  - 接入的固件排在程序最前（FGR-EMG-030），能用触发器把机器自己的固件“装进子弹药”，接入当场改变整把武器的程序结构。
  - 反应去倍率化（FGR-EMG-085）直接消除“隐藏倍率”。
- P3 跨阵营编译（`ProjectA_GDD.md:93`）：原取舍规则“新内容优先加读法和熔合，不优先加新固件”，第 4 步改写为：
  > 新内容优先加通道交互（新端口、新规则）；新固件必须声明读 / 写端口并通过准入（FGR-EMG-014），只改数值的不准入；熔合的定位见 FGR-EMG-044。
- P4 自己运转的家园（`ProjectA_GDD.md:94`）：“反应选择”一词改为“通道交互选择”。炮塔与家园机器运行同一套程序语义，只是没有接入的那部分。

**FGR-EMG-003 本文取代 / 修订的旧条款（第 4 步当天改写正文，不加附注）**

| 位置 | 旧口径 | 第 4 步处理 | 指向本文 |
|---|---|---|---|
| `FG02:20-25` 差距表“具名反应”行 | 分阶段开放命名，每阵营 ≥2 条 | 改为“交互由端口规则产生；首次发现进组合图鉴” | 085、190 |
| `FG02:33-47` FGR-FW-001 | 固件字段无通道声明 | 增“读 / 写端口声明（`fg.TbChannelDecl`）” | 011 |
| `FG02:49-51` FGR-FW-002 | 44 条全量迁移 | 增“44 条与 30 条混合固件全部改为声明写法（FG19A）” | 019 |
| `FG02:60-62` FGR-FW-010 | 读法按载体与字段实现，禁两两特例 | 改写为“规则只写在端口 × 端口之间”，零死对扩为载体 × 端口 | 013、015 |
| `FG02:64-66` FGR-FW-011 | 详情页逐载体读法 | 增“读 / 写端口”与“与现有固件可产生 N 种新交互” | 191 |
| `FG02:68-73` FGR-FW-012 | 只有固定底盘有读法调整 | 扩为底盘特性表（`fg.TbChassisTrait` 9 行全开放，含飞行 S 槽限制） | 140 |
| `FG02:82-83` FGR-FW-020 末句 | 尖刺外装（被动反伤） | 改名“爆炸反应装甲”；`thorns` 字段、反伤公式与数值不动，加装甲块数、起爆破片与定时补块（第 3 层，2026-10-26 用户批准） | 230、233 |
| `FG02:116-127` 机制标记表 | `Thorns` 反伤、`FeedbackHit` 追击 | `Thorns` 显示名随装甲改名；`FeedbackHit` 见缺口登记 | 230、第 19 节 |
| `FG02:137-143` FGR-FW-040 | 先探针核实再命名；倍率结算公式 | 整段由本文取代；原公式作历史说明保留；探针退役为“旧引擎对照”，守门改为模糊测试器 | 085、220 |
| `FG02:145-162` 反应表 16 行 | 14 条纯倍率 | 表头“这一击”改“主结果”，逐行按 FG19B 改写 | 085、086 |
| `FG02:164-178` FGR-FW-041 | 机械化命名、环境反应 | 命名对照作历史保留；“燃烧 + 油污 → 燃烧区”保留为标杆 | 086 |
| `FG02:180-188` FGR-FW-042 | 按阵营批次开放 | 改为“首次发现即开放”；“每阵营 ≥2 条反应”改为“每阵营带来新的端口源” | 190、192 |
| `FG02:190-198` FGR-FW-043 | 弹字、首次慢放、日志、伤害归因 | 反馈保留；`:196` 首次触发记录改指组合图鉴；`:197` 伤害归因改为交互链口径 | 182、190 |
| `FG02:200-209` FGR-FW-050 `:206` | 同参数加法叠加受上限 | 改为“同端口幂等”，混合固件 = 一槽两指令（待用户确认） | 017、044 |
| `FG02:241-251` 负向矩阵首行 | 探针发现不可触发 → 不开放命名 | 改为“模糊测试器发现无源端口 / 死指令 → 登记缺口” | 015、221 |
| `FG02:270-281` FGT-FW-003 | 行为探针对照 | 由 FGT-EMG-030（规则表形状）、FGT-EMG-070（模糊测试器）取代；FGT-FW-001 保留 | 第 16 节 |
| `FG02:285-289` 人工审核 | “知不知道是哪台机器干的” | 增“意外，但看得懂为什么吗” | 第 17 节 |
| `ProjectA_GDD.md:93` P3 | 见 FGR-EMG-002 | 改写 | 002 |
| `ProjectA_GDD.md:217`、`:223-228` | 3×3 电路、接入口按槽顺序插入 | 补一句“槽位顺序即程序顺序” | 030 |
| `ProjectA_GDD.md:236-237` | 熔合；具名反应探针与批次 | `:237` 改为通道制说明并写“已由 FG19 取代 FGR-FW-040～042”；`:236` 待用户确认后改 | 044、085 |
| `ProjectA_GDD.md:385` | 反制“针对你当前正在使用的反应” | 改为“针对你当前正在使用的通道交互” | 160 |
| `ProjectA_GDD.md:581` | 机械名在 FGR-FW-041 定稿 | 改为“已由 FG19 / FG19B 取代” | 086 |
| `FG01:75-78` FGR-SIG-023 | 配额 2、路径超限按槽序撤下 | 规则不变，补“程序容量见 FG19 FGR-EMG-032” | 032、039 |
| `FG15` FGR-SYS-042（`:106-110`） | 60 帧口径 | 待用户确认是否改为 120 帧 | 200 |
| `FG15:156` 成就 | “所有具名反应都触发过”“发现 N 条熔合配方” | 改为“组合图鉴发现 N 种交互”，阈值由 FG15-SYS-04 定 | 183 |
| `FG16` §9、FGR-BAL-050 | 平衡变量含倍率；检查项无递归 | 平衡手段改为代价与上限；检查项加“无限递归 / 凭空复制” | 016、221 |
| `ProjectA_FullGame_Milestones.md:61`、`:147`、`:269`、`:279` | 探针核实、批次开放 | 改为通道制口径 | 085、190 |

第 4 步的逐条执行清单（含看板、卡片、规则、工作流列表、DIGEST、FG-GAP）不在本文，见同事编写的落地手册与修改清单（[build-variety-theme-fit/](../../../../production/design/build-variety-theme-fit/) 目录）。

**FGR-EMG-004 提案前提的更正（以事实底稿为准）**

| # | DESIGN.md 原前提 | 底稿事实 | 本文采用 |
|---|---|---|---|
| 1 | 弹体 2 代 / 召唤 2 代 / 内核硬顶 3 代、`JobProjectile` 分裂处改造（§5.5） | 这些在旧细胞阶段 `SimWorld`；正式版战斗内核 `CombatKernel` 的弹体**没有代际**，一发弹体最多命中一个单位（`Sim/Combat/CombatData.cs:30-44`、`CombatLogic.cs:1644-1663`；底稿 03 §0.1、§4B） | 代际是新设计，落在 `CombatKernel`（FGR-EMG-031、045） |
| 2 | `Packet` 加子载荷、要进 Burst（§5.5） | `Packet` 字段不进内核；战斗里固件效果来自 `CarrierReadings.Build` → `CombatReading`（`GL/Campaign/Content/CarrierReadings.cs:231-346`；`GL/Campaign/Combat/CombatSite.cs:678-731`） | 子载荷以内核“程序表”表达，与武器表同样去重、进快照（FGR-EMG-045） |
| 3 | 电路板让固件落格，位置决定上下游（§5.5） | 固件不落在 3×3 格；机器 2 个固件槽插在链尾前，接入固件插在接入口那一格之后（`GL/Campaign/Blueprint/BlueprintCircuitCompiler.cs:219-243`）；内核读扁平列表（`CombatSite.cs:751-766`） | 不落格；“槽位顺序即程序顺序”（FGR-EMG-030），落格列为待用户确认 |
| 4 | 8+1 种车体（§3，原 7 种） | 2026-10 曾只有 4 种；**2026-12-10 [ADR-OVR-001](../../../../production/design/full-game/adr/ADR-OVR-001-车体与组件全面重塑及去车头挂点.md) 已全量落地 `fg.TbChassis` 8+1 车体与 8 类 `ushort` 寻路** | 9 条现行底盘特性全部开放（`reserved=0`，FGR-EMG-140） |
| 5 | 可破坏地形（F.2 #11） | 地形不可破坏；战斗内核没有地形网格，只有障碍圆（底稿 03 §8） | 分阶段：先场地物长期留存与残骸掩体，再有限地形改变（FGR-EMG-150～154） |
| 6 | 物质格子（F.4） | 场地物是圆形区域列表 `NativeList<CombatZone>`（`Sim/Combat/CombatTypes.cs:329-357`），无网格 | 物质斑块（FGR-EMG-081） |
| 7 | 追射 `FeedbackHit` 没有消费方 | C# 游戏代码里**连定义都没有**，只在 `ComposeEngine/src/ComposeEngine/Builtin/Modules/FeedbackLoop.cs:23` 写入、`fg.TbStatusTag` 里登记为机制标记（底稿 03 §11.4、01 D-14） | 缺口描述按此写（第 19 节） |
| 8 | 16 条里 14 条是倍率 | 14 条纯倍率、1 条倍率 + 附加燃烧（腐蚀灼烧）、1 条倍率 + 附加 + 残留区（爆燃）；蒸汽、粘滞倍率 1.0；脆裂不可达（`tools/fgdata_reaction.py:60-93`；底稿 02 §3.2） | 按底稿数字 |
| 9 | 约 39 条机制型、约 5 条偏参数 | 人工归类：机制型 23、混合 13、数值型 8（底稿 01 §1，主观） | 数值型与混合型都要过准入（FGR-EMG-014） |
| 10 | 热更唯一碰内核 = `Battle/SimBridge.cs` | 正式版门面是 `GL/Campaign/Combat/CombatSite.cs`（`:1708-1711`） | 本文一切内核入口经 `CombatSite` |
| 11 | 事件有“接入 / 断开 / 拾取 / 定时 / 进场 / 离场 / 穿透 / 分裂” | 内核未找到这些事件（底稿 03 §4B-1）；接入 / 断开在热更 `SignalUplinkService`，是否广播未核实 | 新建内核事件枚举；热更来源的事件在步边界注入（FGR-EMG-066） |

**FGR-EMG-005 生效门禁**
- 第 4 步之前，本文与 FG19A / FG19B、ADR-EMG-001、FG-EMG 卡片草稿都是草案：工人不得按其施工；不得新增“只改数值”的固件；不得新增按固件 ID 两两配对的反应特例。
- 本机 M9 剩余的 FG9-BAL-01、FG9-E2E-01 照旧口径完成，不调反应倍率与固件数值；不得不改时，表值旁标“临时值，由 FG-EMG 重定”。
- M10 收尾（RAID-01 复核修复、E2E-01）照旧完成，作为大改前回归基线（第 12 节）。

---

## 2. 通道模型总则

### 2.1 数据形状

**FGR-EMG-010 端口注册表 `fg.TbChannelPort`**
- 所有可读、可写的量都必须先在本表注册，ID 只能用第 2.3～2.8 节命名总表里的写法。新增端口要先改本文命名总表，FG19A / FG19B 不得自行使用未注册端口（需要时在附录末尾列“新端口申请”，合并日并入本文）。不设族级端口“任一地面液体”：对任一液体斑块做 modify 的声明（蔓延、桥接、底盘拖带 / 拖挂）按 8 个液体端口各写 1 行（FG19A 申请 B1 取其备选，即 FG19A 现行写法）。
- 字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `id` | string | 端口 ID，`<族前缀>.<名>`，小写 ASCII，如 `mat.oil` |
| `family` | enum `EmgFamily` | 13 个通道族之一（2.3 节，`prop.*` 与 `ent.*` 同属“实体”族） |
| `code` | ushort | 内核用的稳定整数码，**永不复用**。分段：语法 100～199，元程序 200～299，事件 300～399（= 300 + 事件码），物质 400～499（= 400 + 物质码），能量 500～599，实体 / 属性 600～699，场 700～799，协同 800～899，相态 900～999，底盘 1000～1099，地形 1100～1199，劫持 1200～1299，节拍 1300～1399 |
| `dirs` | flags | 可读 / 可写 / 两者 |
| `numericOnly` | bool | 只改本载荷的数字（伤害、冷却、半径、扇角、穿甲）。准入时不算“写端”（FGR-EMG-014） |
| `perceive` | bool | 是否算“感知类读端”。语法族、元程序族恒为 false |
| `carrierImpl` | bool | 写这个端口是否需要按 5 种载体各有一份内核实现（FGR-EMG-018） |
| `unit` | string | 幅度单位：秒 / 米 / 份 / 量 / 比例 |
| `nameKey` / `descKey` | string | `emg.port.<id>.name` / `.desc` |
| `shape` / `color` | string | 图标形状为主、颜色为辅（色盲安全，B15） |
| `stage` | int | 从 FG-EMG 第几阶段起可用（1～4） |

- 四列 `dirs` / `perceive` / `carrierImpl` / `stage` 不逐行手填，按下列推导规则生成（`tools/fgdata_emg.py` 生成时套用，表校验比对）；2.4～2.7 节命名总表里显式写出的值优先于推导：
  - `dirs`：2.4 节“方向”列写明的照写；其余端口一律“两者”（可读可写）。事件端口按第 4 节表：“可发出 = 是”的为两者，其余只读。
  - `perceive`：族不是语法、元程序时为 true；语法、元程序族恒为 false。
  - `carrierImpl`：族属于语法、物质、能量、场、实体（`ent.*` 生成类与 `prop.*` 写端）时为 true；事件、协同、相态、底盘、地形、劫持、节拍族为 false（由规则或内核统一结算，不按载体各写一份）；元程序族上面两类都没点名，按编译期指令（作用于下游程序段、不直接结算载荷）取 false（EMG1-DATA-01 补，待用户复核）。
  - `stage`：默认取 2.3 节族阶段（地形族取 2）；例外：`ter.obstacle`、`ter.cover`、`fld.deflect`、`chs.moving` 为 1（内核已有障碍圆、残骸、敌方偏折场与单位移动状态，FG19A 申请 A1；`chs.moving` 读哪个内核字段在阶段 1 开工时核实，否则燃迹、拖尾整条切轨会被推到阶段 3）；`grm.anchor` 为 3（随熔合接线交付，FG19A N43）；阶段 1 无人引用、也没有阶段 1 生产者的端口记到第一个读者 / 写者落表的阶段（EMG1-E2E-01，FG-GAP-183，按推荐默认执行（2026-10-30），待用户确认）：`evt.enter`、`evt.leave`、`evt.phase`、`ent.unit`、`ent.wreck`、`prop.flammable`、`prop.magnetic` 为 2，`evt.beat`、`evt.ping` 为 3，`evt.hijack`、`evt.seize`、`evt.release` 为 4；物质、能量、相态写端在阶段 1 走过渡动词（FG19A 第 3.2 节），`stage` 仍记 2。
  - `numericOnly`：只有 2.4 节标“是”的三个 `grm.mod.*` 为 true，其余全部 false。`prop.mass`、`prop.integrity`、`prop.conductive`、`prop.flammable` 作写端时 `numericOnly = false`（它们被场、撞击、传导、点燃规则读取，属跨通道量；并入 FG19A 申请 A6）。

**FGR-EMG-011 声明表 `fg.TbChannelDecl`（“声明读 / 写通道”的数据形状）**
- 固件、混合固件、作战组件、功能组件、结构模块、底盘特性、敌方单位行，全部用本表声明自己读 / 写哪些端口。一行一条声明：

| 字段 | 类型 | 说明 |
|---|---|---|
| `owner` | string | 内容 ID，原样沿用：`fw_*`、`fw_mix_*`、`comp_*`、`func_*`、`struct_*`、`chassis_*`、敌方单位行 ID |
| `ownerKind` | enum `EmgOwnerKind` | firmware / component / structure / chassis / enemy |
| `seq` | int | 同一 owner 内的序号（从 1 起）；`(owner, seq)` 唯一 |
| `dir` | enum `EmgDir` | read / write |
| `port` | string | `fg.TbChannelPort.id` |
| `role` | enum `EmgRole` | 读：`trigger`（端口发生时执行本 owner 的写端）、`condition`（端口为真时才生效）、`sense`（读量值决定幅度）、`scope`（扩大读取范围，如中继）。写：`emit`（排放 / 产生）、`modify`（写入载荷参数）、`spawn`（生成实体或子载荷）、`inject`（注入能量或累积量）、`apply`（施加状态 / 相态） |
| `amount` | float | 主幅度，单位按端口 |
| `param2` | float | 副参数（如触发器的份数、定时秒数、近炸半径） |
| `carriers` | flags | 适用载体：射弹 / 格斗 / 无人机 / 力场 / 布区的分号组合；全部填 `all`（fg 表不许留空，按代码事实改，EMG1-DATA-01） |
| `heat` | float | 本条声明附加的每发热量（可为 0），计入 FGR-EMG-016 |
| `textKey` | string | `emg.decl.<owner>.<seq>`；读法说明由“端口 × 载体”短语生成（沿用 `tools/fgdata_firmware.py` 的 `reading_text` 生成做法），不手写 |
| `stageGate` | int | 本条从哪一阶段起生效；未生效前该 owner 继续走旧 `readFields`（FGR-EMG-019） |

- 声明表**只**描述 owner 自己；任何列里出现另一个内容 ID（除 `owner` 列）即为非法（FGR-EMG-013）。

**FGR-EMG-012 指令类别由声明推导，不另填**
- 编译器按 owner 的写端推导它在程序里是哪一类指令，优先级从高到低：
  1. 写 `grm.trig` → **触发**
  2. 写 `grm.anchor` → **接线**（只连接前后两条指令，本身不放子载荷、不结算效果，FG19A 第 4.1 节）
  3. 写 `meta.*` → **元程序**
  4. 写 `grm.mod.*` → **修饰**
  5. 其余 → **效果**（排放物质、注入能量、施加相态、生成实体、发出事件）
- 写 `grm.inherit` 的指令按第 5 条推为效果，作用域是整个程序（编译期生效，FGR-EMG-033；FG19A 申请 A11）。
- 一条固件可以同时有类别写端和效果写端。效果写端挂在这条指令所在的节点上（FGR-EMG-031）。
- 修饰类指令的读端（包括 `role = trigger` 的事件读端，如霰射、广角读 `evt.fire`，跳弹、回旋读 `evt.hit`）只决定该修饰在哪一类结算上生效：`evt.fire` = 出手时写入载荷，`evt.hit` = 命中时生效，`evt.bounce` / `evt.pierce` 同理。它不产生额外结算、不放子载荷；被继承时读端随修饰一并带上（FGR-EMG-033）。“触发器”语义只属于写 `grm.trig` 的指令（FGR-EMG-034）。

### 2.2 规则

**FGR-EMG-013 禁止固件 ID 特例**
- 编译器（`BlueprintCircuitCompiler`、新程序编译器）、`CarrierReadings`、战斗内核（`Sim/Combat/`）、所有规则表（`fg.TbChannelRule`、`fg.TbPhaseRule`、`fg.TbFieldCarrierRule`、`fg.TbChassisTrait`）都不得出现 `fw_`、`comp_`、`func_`、`struct_` 开头的 ID 判断。底盘特性按“状态端口 / 载体类别”生效，不按底盘 ID 写进别处的分支（FGR-EMG-141）。
- 自检 `FgEmergenceRuleAuditSelfCheck`：扫上述表的非 owner 列与 `Sim/Combat/`、编译器源码里的字符串字面量，命中即失败。
- 过渡豁免只有两条现存装配反应（FGR-EMG-021），不得新增。
- 审计范围按代码事实加宽（EMG1-DATA-01）：除 `fw_` / `comp_` / `func_` / `struct_` / `chassis_` 字符串字面量外，还扫组件 / 固件 / 底盘 ID 常量引用（`ComponentCatalog.*Id`、`FirmwareCatalog.*Id`、`ChassisCatalog.*Id`）与 ID 配对检测函数，按“文件 | 符号 | 出现次数”比对；扫描范围另含编译器调用的 `BlueprintCircuitBoard.cs`（热量 / 带宽函数）与 `GL/Campaign/Emergence/`。扫描发现 7 条早于 FG19 的存量判断（编译器 3 处：静默标记器、铸造重炮开火方式、散热鳍；`BlueprintCircuitBoard` 热量函数里重炮 + 过载配对积热 4 处与中继带宽 1 处；`CarrierReadings` 固定底盘分支 1 处），它们不是装配反应、不进豁免，登记 FG-GAP-169 作只减不增的存量清单，按承接卡逐条清零（编译器与热量侧最迟阶段 2 出口，中继带宽与固定底盘分支最迟阶段 3 出口）。

**FGR-EMG-014 新固件准入（现有固件改造同标准）**
- 至少 1 条读端，且端口的 `perceive = true`（事件、物质、能量、属性、相态、场、协同、底盘状态、地形、劫持、节拍）。
- 恒真事件（`evt.fire` 每次出手都发、`tmp.beat` / `evt.beat` 每拍都发，与世界状态无关）作 `trigger` 时**不计**准入读端，这条固件另需至少一条 `sense` / `condition` 感知读端（FG19A 申请 A12；FG19A 第 1 节 6 条与 N05 已按此补读端）。FGR-EMG-034 的“触发器恰好读 1 个事件端口”只管触发计数，不使恒真事件满足准入。
- 至少 1 条写端，且端口的 `numericOnly = false`。只有 `numericOnly` 写端的固件不准入。
- 感知读端与准入写端分属至少 2 个不同的通道族（用户批准口径 DESIGN F.4“至少接 2 个通道，读 1 个、写 1 个”；`prop.*` 与 `ent.*` 同属实体族，读写都在实体族内不算 2 个通道）。`FgChannelAdmissionSelfCheck` 同步判定。按此口径，扩口、桥接、处决三条都以 `evt.hit` trigger 作跨族的感知读端（FG19A 第 0.3 节口径 1、第 1 节第 12、23、36 行）：扩口另读 `prop.mass` sense，桥接另读 `prop.conductive` sense，处决另读 `prop.integrity` condition；不改读 `fld.*` / `en.*`，因为这两族阶段 2 才有，按整条切轨（FGR-EMG-019）会把这三条推迟到阶段 2。
- 读端、写端在 5 种载体上都要有落点（FGR-EMG-015）。
- 自检 `FgChannelAdmissionSelfCheck` 对 `fg.TbFirmwareKind` 全部行（含 30 条混合固件，按展开后的两条父声明判）逐条判定，不通过即失败。现有 8 条数值型（霰射、扩口、广角、装甲击穿、反应增幅、谐振、磁聚、冲击波）与 13 条混合型的改造方案在 FG19A，必须在阶段 1 结束前全部通过（`stageGate` 允许机制分阶段生效，但声明在阶段 1 就要写齐）。
- 敌方单位行、预制固件（FG08 遗迹、FG13 舰队）同样按本条准入，但分阶段判：阶段 1 只判玩家侧（44 条 + 30 条混合）；云端澄净的排放行（喷淋池、液氮池、油污爬行者油迹等迁入斑块的行，`ownerKind = enemy`）在阶段 2 随 EMG2-MAT-02 写声明并过准入；其余敌方行在阶段 4 随 EMG4-HIJ-01（敌方同程序）判；预制固件在各自的承接卡里判。

**FGR-EMG-015 零死对（载体 × 端口）**
- 规则一（实现完整）：`carrierImpl = true` 的写端口，在 `fg.TbPortCarrier`（FGR-EMG-018）里 5 种载体都有行。
- 规则二（行为可见）：固件（`ownerKind = firmware`，含混合固件展开后的两条）的每条声明在 5 种载体上都要产生可观察的行为差异；部件、结构模块、底盘特性、敌方单位行的声明只在其自身载体或宿主上验证开 / 关差异（FG19A §2“部件写端只在自身载体上有实现”）。判定沿用并扩展 `Assets/Editor/QA/FgReadingMatrixSelfCheck.cs` C 段（`:318-354`）的“读法开 / 关行为指纹必须不同”断言，扩到“声明开 / 关”与“在程序首位 / 末位”两种位置。例外（EMG1-FW-02，FG-GAP-177；按推荐默认执行（2026-10-30），待用户确认）：固件声明的 `carriers` 是子集时，只在所列载体上验证；子集只允许用于触发事件按 FGR-EMG-060“发出者”列在其余载体上本来就不发的情况（如 `evt.bounce` 不在格斗 / 力场 / 布区发），其余载体上整条不编译、程序树预览给原因 `emg.compile.carrier_na`“本载体不适用”、读法同句写明，不得静默无效。
- 规则三（有源）：每个读端口至少有一个正常游戏可获得的写者（固件、部件、敌人、世界常驻源）。“动能无人挂所以脆裂打不出来”（FG-GAP-052）这类无源端口不得存在。已在 `fg.TbChannelPort` 注册、但没有任何声明或规则引用的端口（例：相关新固件落表前的 `meta.*`、`hij.hack` 这类只写端口，以及 `evt.ping`——既没人写也没人读，规则三的“读端有写者”判不到它们），同样算无源缺口：列入模糊测试器与表校验的“已登记缺口”清单，不得静默通过；端口 `stage` 不高于当前阶段、到该阶段出口仍无人引用即失败（FGR-EMG-221，第 12 节新固件落表）。阶段出口口径（EMG1-E2E-01 定，FG-GAP-183，按推荐默认执行（2026-10-30），待用户确认）：本阶段已交付生产者的事件端口（内核生产点或热更层注入；总线按需入队，没有读者时观察不到，生产者清单与覆盖自检见 `FgEmergenceFuzzSelfCheck.EventProducers`：阶段 1 为 `evt.split` / `kill` / `impact` / `push` / `react` / `absorb` / `uplink` / `unlink` / `pickup`）算有写者引用，读者落表前记缺口、不判失败；既无声明引用、也没有本阶段生产者的端口，`stage` 记到它第一个读者 / 写者落表的阶段（见 FGR-EMG-010 `stage` 推导的例外表），出口模式断言为 0。
- 规则四（可达）：`fg.TbChannelRule` 每一行的两侧端口都有源，且模糊测试器在固定用例集里至少触发过一次（FGR-EMG-221）。
- **EMG1-GRM-01 已落地（2026-10-29）**：`carrierImpl` 的语法 / 修饰端口（`grm.mod.*`、`grm.inherit`、`grm.trig`）在 `fg.TbPortCarrier` 里 5 载体齐全（补了连锁、折返、绕行、威力、继承的行）；9 个非纯数值修饰 × 5 载体的“有修饰 / 去掉修饰”行为指纹对照见 `Assets/Editor/QA/FgEmgGrammarSelfCheck.cs` B 段（FGT-EMG-016）。

**FGR-EMG-016 代价规则**
- 三种代价，全部在编译时确定、在预览里分项显示（FGR-EMG-038），超出时降级而不是拒绝编译：

| 代价 | 计算 | 超出时 |
|---|---|---|
| 热量（每发） | Σ 指令热量（`fg.TbFirmwareKind.heat`，混合固件两父相加，沿用现规则）+ Σ 声明 `heat` + Σ 触发节点（`emg.heat.trigger_gen` × 子节点代号）+ `emg.heat.per_child` × 全树子载荷份数 + 元程序加成（FGR-EMG-042）+ 规则开火者代价（`fg.TbChannelRule.cost.heat`：本行在开火时可判定成立时记给开火者，**取代**相关指令的表值热量、不叠加；全表只有熔穿过载 P03 填 25，取代过载表值 15，不进过载声明 `heat`；P03 保留 `ReactionSpent` 门控冷却的原语义；FG19A 申请 A14、FG19B P03、FG19B 第 9 节第 16 条） | 沿用现有积热与过热停火（`Overheat`），不禁止 |
| 弹载容量 | 每个节点能装的指令数，逐代减半（FGR-EMG-032） | 装不下的指令不编译，预览写原因 |
| 刷写带宽 | 母机同时维持的“已刷写指令”总数上限（FGR-EMG-036） | 新放出的实体程序从末尾截断 |
- 暴露（FG16 §9）只按根载荷的发动计一次，子载荷与元程序重复执行不重复计暴露（待用户确认，第 14 节）。

**FGR-EMG-017 同端口幂等（数值不叠加）**
- 重复判定键 = （写端口, 角色, 生效事件, 目标 / 面过滤, 延迟）。同一节点内键完全相同的写端只生效一次，取幅度大者，第二条显示“重复修饰无效 / 重复排放无效”；键不同的各自结算，都计热量。
  - “生效事件”取该指令的事件读端（无事件读端记为“出手”）。例：腐蚀弹头（`evt.hit` 排 `mat.acid`）与酸液（`evt.expire` 排 `mat.acid`）键不同，命中、终结各排一次；锁定缓存（`evt.hit` 发 `evt.marked`）与广角（`evt.fire` 发 `evt.marked`）键不同，各自生效。
  - “目标 / 面过滤”按端口分两种合并方式：
    - `grm.mod.bounce`：面过滤（单位 / 非单位面）是键的一部分，各面分别取剩余反弹次数的大者。例：[跳弹, 壁撞] 两种反弹都生效——撞单位按跳弹改向下一目标，撞障碍 / 残骸 / 固态斑块按壁撞反弹（兑现 FG19A D-09“三者不再共用一个字段”）。
    - `grm.mod.homing`、`grm.mod.chain`：过滤是目标偏好，不进键；幅度（转向量 / 跳数）取大，偏好按固定顺序合并。homing 沿用 FG19A 0.3 #8：已标记 > 热信号 > 最近；chain：只跳已标记 > 导电优先 > 最近。例：[电弧, 标记跳转] 跳 2 次，先找已标记目标、再找导电目标，同时每跳仍注入电荷（`en.elec` 键与 chain 无关）。
      - 编译产物（EMG1-PRG-01）：合并后只留 1 行，偏好写在该行 `EmgInstr.Flags` 的 `PreferMarked` / `PreferHeat` / `PreferConductive` 位（由写同键各条指令的读端推出、按位并），内核按上述固定顺序挑目标；chain 只有“已标记”一种偏好时只跳已标记目标（FG19A 第 1 节第 20 行）。内核执行归 EMG1-GRM-01。
      - **EMG1-GRM-01 已落地（2026-10-29）**：连锁挑目标 `CombatLogic.EmgChainPick`（`Main/Sim/Combat/CombatLogic.Grammar.cs`），格斗 / 力场 / 布区的锚定连锁与子弹药连锁都走它；寻的挑目标 `EmgPickHoming`（已标记 > 热信号 > 最近；**EMG3-CHS-01 修复轮（2026-11-05）**：开火时已有开火目标、偏好都不成立（没有已标记、候选间没有热差）时留在开火目标上，不改锁“最近”——与“没有偏好 → 开火目标”同一口径；目标中途阵亡的重选仍取最近）；反弹单位面 / 障碍面分开计（弹体 `BounceLeft` / `BounceObs`），残骸面接口 `EmgBounceFace(…, EmgCode.FaceWreck)` 由 EMG1-ENT-01 接上。
  - 不同端口从不互相作废：[回波, 装甲击穿] 各自的 `en.kinetic` 若生效事件不同即各自结算；[电容蓄力, 电弧] 的 `en.elec` 同理。
- 唯一能让同一键多次结算的结构是元程序“复制 / 循环”，它们付热量（FGR-EMG-042）。
- 取代 `FG02:206` 的“同参数加法叠加受上限”。

**FGR-EMG-018 端口 × 载体实现表 `fg.TbPortCarrier`**
- 由现有 `fg.TbCarrierReading`（字段 × 载体 → 内核动词，140 行，`tools/fgdata_reading.py`）扩展：加 `port` 列，把“字段”换成“端口”。旧字段行保留到双轨期结束（FGR-EMG-019）。
- 每行：`port`、`carrier`、`verb`（内核动词，现有 25 个 `CarrierReadingVerb` 加本文新增动词，见 ADR-EMG-001）、`a/b/c`、`mag`（幅度乘到哪个参数）、`textKey`。
- 内核只认动词与参数，不认端口名以外的任何内容 ID。
- **EMG1-GRM-01 已落地（2026-10-29）**：新动词登记为内核枚举 `EmgVerb`（`CombatTypes.Emergence.cs`，码 = `EmgCatalog.Verbs` 下标 + 1：Steer 26 … Field 44、Inherit 45；旧 25 个 `CarrierReadingVerb` 不变）。飞行载荷（SpawnFlight 根弹体、无人机实体化子弹、子弹药）由内核按新动词执行；格斗 / 力场 / 布区上解析成旧动词（1～25）的根节点行由热更层 `CombatSite.FoldProgramReadings` 折进读法，新动词在出手时由内核读根节点执行。写 `grm.mod.*` 的固件已切声明轨，不再按旧修饰字段结算（FGR-EMG-019 不两轨同时结算；其余字段切轨归 EMG1-FW-01，炮塔读法不动）。
- 阶段 1 掩体规则（EMG1-GRM-01，按推荐默认执行（2026-10-29），待用户确认）：`emg.stage ≥ 1` 时力场脉冲打不到障碍 / 残骸背后的单位（主目标除外）、布区投放被截停在撞点前；`grm.mod.lob` 越障、`grm.mod.pierce` 越过残骸。`emg.stage = 0` 时逐字旧行为。

**FGR-EMG-019 双轨迁移**
- `stageGate` 未到（高于运行时总开关 `emg.stage`，ADR-EMG-001 ⑮）的声明不生效，该 owner 继续走旧 `readFields` → `CarrierReadings` 路径（`CarrierReadings.cs:231-346`）。同一 owner 同一阶段只能走一条轨，不得两轨同时结算（自检比对）。
- 整条切轨：一个 owner 的全部声明取同一个 `stageGate`，取值 = 它用到的端口里最晚可用的阶段（FG19A 第 0.3 节口径 2、申请 A2；物质、能量、相态写端按阶段 1 过渡动词计 1，见 FGR-EMG-010 `stage` 推导末句与 FG19A 第 0.3 节口径 3，表校验按此判“stageGate 不得早于端口可用阶段”）；表校验发现同一 owner 的 `stageGate` 不一致即失败（FGT-EMG-001）。
- **EMG3-FW-01 已落地（2026-11-05）**：阶段 3 起 `stageGate ≤ 3` 的 owner 全部单轨——`EmgCatalog.PendingPorts` 只剩 `grm.anchor`（N43 接线随 EMG3-FUSE-01）；`evt.react` 读端由“载荷结算中成立的规则另按载荷宿主发 `evt.react`”接通（`CombatLogic.EmgReactHosted`，反应增幅 D-12），`prop.heat` modify 由内核散热执行（散热鳍：声明幅度 = 散热件那份散热，`condition` 物质斑块里 × `param2`）。声明轨 owner 的旧字段只保留“本机出手上仍由过渡 / 折叠字段执行”的那几个（FG19A 第 0.3 节口径 3：排放 linger / trail、动能 echo、伴飞 inherit、处决 / 腐蚀 explode；数值端口折叠 scale / spread / armor / capacitor），其余旧字段不结算、读法说明也不再写；过渡字段换内核新动词在阶段 4 结束前完成（本条第 3 点，DEBT-EMG3META01-01）。读法说明全部按声明生成（`fgdata_firmware.decl_text`）。stageGate = 4：表内 0 个（`comp_claw` 拆解拾取碎屑一条为预留、未落表）。自检 `FgReadingMatrixSelfCheck` C5（FGT-EMG-055 / 003 阶段 3）。
- 阶段 4 结束时旧 `readFields` 列只保留作存档对账，不再被战斗读取；`GeneCatalog` 旧基因编译（`BlueprintCircuitCompiler.cs:279-310`）只保留给 `TotalNormalizedDamage` 预览，ADR-EMG-001 决定是否一并退役。**EMG4-CLEAN-01 落地（2026-11-12）**：战斗入口（机器装配、炮塔、试验场、敌方组装武器）只读声明参数 `fg.TbChannelDecl.legacy` 列，不再读 `readFields`；根节点条件 / 随机下游的读法贡献记成程序尾段的根节点读法行、由内核按放行位补执行（`EmgGatedReading`）。过渡字段仍按旧字段名查 `fg.TbCarrierReading` 的字段 × 载体行取旧读法动作（该表旧行因此仍是参数字典），“换内核新动词”未做，登记 FG-GAP-216、ADR-EMG-001 第 9 节 U6，待用户复核（默认保留）。**EMG4-E2E-02 阶段 4 出口裁决（2026-11-12，按默认执行，待用户复核；ADR-EMG-008 决定 3）**：`fg.TbCarrierReading` 的字段 × 载体行保留为过渡字段（排放 linger / trail、动能 echo、伴飞 inherit、处决 / 腐蚀 explode、反馈 feedback；数值折叠 scale / spread / armor / capacitor）的**参数字典**，由声明参数 `legacy` 列按旧字段名查表；`readFields` 列只作存档对账、战斗不读（`FgReadingMatrixSelfCheck` C5b）。本条第 3 点“过渡字段换内核新动词”不再是阶段 4 的出口条件；要迁移（把 `legacy` 列改成“载体:动作:a:b:c:mag”或并入 `fg.TbPortCarrier`）另开阶段 4 之后的卡，行为逐字等价、旧旅程全量回归。

**FGR-EMG-020 附录 FG19A / FG19B 必须遵守的规则**
- FG19A（固件与部件通道映射）：
  1. 覆盖 44 条正式固件、30 条混合固件（按两父展开说明）、32 个实体组件对应的声明（作战 / 功能组件及 7 个结构模块）、9 条底盘特性、敌方单位行（`ownerKind = enemy`，先列云端澄净的排放行，合并云端后补全；准入阶段见 FGR-EMG-014 末条）的 `fg.TbChannelDecl` 行，以及每个写端在 `fg.TbPortCarrier` 的 5 载体行。
  2. 每条固件写明：推导出的指令类别、旧 `readFields` → 新端口对照、`stageGate`、准入判定结果。
  3. 8 条数值型与 13 条混合型逐条给改造方案，满足 FGR-EMG-014；同时修正底稿 01 §5 的高 / 中严重度文案不符项（D-01～D-17）。
  4. 只用本文注册的端口；内容 ID 一律不改；生物残留项按第 11 节。
- FG19B（物质与反应表）：
  1. `fg.TbMatter` 17 行（物质 ID 用 2.5 节），属性列按 FGR-EMG-080。
  2. `fg.TbChannelRule`：每行 `id`、`stableKey`、`pairKind`、`a`、`b`、`condition`、`mainKind`、`product`、`params`、`consume`、`side`、`priority`、`named`、`cost.heat`（开火者代价，FGR-EMG-016）、文本键；`mainKind` 只能是 S / T / B / P（FGR-EMG-085），`product` 与伴生产物 `params.by` 只能取 2.9 节封闭清单。`named` = 本行计入哪个图鉴条目（填某个 `reaction_*`，不进图鉴填 `none`）：一个条目可以对应多行，触发次数与首次发现按 `named` 的稳定键记，现有 16 条的存档计数键因此不变；`reaction_marktag` 是唯一没有规则行的条目（FGR-EMG-084；FG19B 第 9 节第 13 条）。
  3. 现有 16 条 `reaction_*` 保留 ID 与 `StableKey`，逐条改写主结果（FGR-EMG-086）；2 条装配反应给出端口化表达（FGR-EMG-021）。
  4. `fg.TbPhaseRule`（7 个累积量，2.7 节）、`fg.TbFieldCarrierRule`（FGR-EMG-122）、`fg.TbEntityProfile`（材质默认属性，FGR-EMG-111）。
  5. 状态位：沿用现有位号（`Sim/Combat/CombatTypes.cs:89,98`，已用 26 / 31 位，见底稿 02 §2.1），新沾染只占空位 26～29（FG19B §3.2 结论，30 留空；FG19B 第 9 节第 7 条）；ADR-EMG-001 已决定不把 `Status` 扩到 64 位，相态与累积量另存实体相态块，不够时后备为独立 `Coat` 掩码（ADR 第 7 节第 8 条）。
- 两份附录的数值都写进 Luban 数据源，表名用本文给出的名字；数据源文件按 ADR-EMG-001 ① 拆两份、全路径书写：FG19A 的数据进 `tools/cell_tables/fgdata_emg.py`，FG19B 的数据进 `tools/cell_tables/fgdata_matter.py`（ADR 第 7 节第 12 条）；调参键用 `emg.` 前缀进 `fg.TbHomeTuning`（沿用 `combat.*`、`reading.*` 同表做法；若 ADR-EMG-001 另立调参表，以 ADR 为准）。

**FGR-EMG-021 两条装配反应的过渡豁免**
- 标记跳转（`MechanicalReactionCatalog.cs:80` `DetectMarkJump`）与熔穿过载（`:95` `DetectMeltOverload`，铸造重炮机 + 过载）目前按“组件 + 固件”识别，属于 ID 配对。标记跳转由 FG19A `fw_marktag` 自己写的“只跳已标记”`grm.mod.chain` 承接，不设规则行（FG19B §4.1 A1；计数路径见 FGR-EMG-084）；熔穿过载在阶段 2 由 FG19B P03 改写为端口规则（重型射弹载体的单次动能 × 同一次命中注入的结构积热 → 熔穿，开火者代价见 FGR-EMG-016），行为与现有结果一致（FGJ-M1 回归）；两条都端口化后撤销豁免。FGJ-M1 回归断言加：铸造重炮 + 过载：首发即触发熔穿过载（溅出熔融金属、目标进入熔穿）、本发积热 65；切割束 + 过载：每发积热 = 基础 + 15，不触发 P03（光束动能 0）。（2026-10-27 并入 FG19A §8.1 A14）

- **EMG2-REACT-01 已落地（2026-11-02）**：两条装配反应端口化、豁免撤销（审计豁免数 = 0）。熔穿过载 = P03（`CombatLogic.EmgMeltOverloadHit`：同一次命中注热 ≥ 0.15 × 300 且单次动能 ≥ 40 → 命中点熔融金属 4 份 + 目标结构积热置 1.0 进入熔穿；开火者代价 `cost.heat` 25 取代写 `en.heat` 固件的表值热量，判定 = 重型射弹载体 + `en.heat` 写端，`EmgRuleCatalog.CostRuleApplies`）；旧“本发额外穿甲 +30%”退役（预期差异）。标记跳转判定改为“以 `evt.marked` 为条件、写 `grm.mod.chain`”（`EmgRuleCatalog.AssemblyReactionId`），删 `DetectReactionId` / `DetectMarkJump` / `DetectMeltOverload`，FG-GAP-169 的热量侧 4 处清零。
### 2.3 命名总表 · 13 个通道族（FG19A / FG19B / 卡片统一使用）

| # | 族 ID | 端口前缀 | 名称 | 固件怎么接 | 本文节 | 阶段 |
|---|---|---|---|---|---|---|
| 1 | `grammar` | `grm.` | 语法（修饰 / 触发 / 继承） | 修饰写进下游载荷；触发器放出子载荷；子体继承修饰 | 3 | 1 |
| 2 | `meta` | `meta.` | 元程序 | 作用于下游程序段的编译器指令 | 3.4 | 3 |
| 3 | `event` | `evt.` | 战斗事件总线 | 挂在事件上当触发源，或往总线发事件 | 4 | 1 |
| 4 | `matter` | `mat.` | 物质层 | 排放 / 吸收某种物质 | 5.1 | 2 |
| 5 | `energy` | `en.` | 能量传导 | 注入电 / 热 / 磁 / 动能 | 5.2 | 2 |
| 6 | `entity` | `ent.` `prop.` | 一切皆实体 | 读写实体属性；生成实体 | 6 | 1 |
| 7 | `field` | `fld.` | 场与载体互作 | 力场、布区改变穿过它的载荷与单位 | 7.1 | 2 |
| 8 | `squad` | `sqd.` | 跨机协同 | 中继转发友机事件 | 7.2 | 3 |
| 9 | `phase` | `phs.` | 状态与相变 | 累积到阈值即变相 | 5.3 | 2 |
| 10 | `chassis` | `chs.` | 底盘读法 | 底盘特性设置状态端口 | 7.3 | 3 |
| 11 | `terrain` | `ter.` | 地形与永久改变 | 读写障碍、水面、掩体、地面材质 | 7.4 | 2 / 4 |
| 12 | `hijack` | `hij.` | 敌方与劫持 | 入侵量、被劫持、被夺控 | 7.5 | 4 |
| 13 | `tempo` | `tmp.` | 时间节拍 | 按全局节拍的周期与相位对齐 | 7.6 | 3 |

### 2.4 语法与元程序端口

| 端口 | 码 | 方向 | numericOnly | 含义 |
|---|---|---|---|---|
| `grm.trig` | 100 | 写 | 否 | 触发器：在读端声明的事件上放出子载荷；`amount` = 份数，`param2` = 事件参数（定时秒数 / 近炸半径） |
| `grm.inherit` | 101 | 写 | 否 | 扩大继承：让触发器、效果指令也被刷写（默认只刷写修饰，FGR-EMG-033），或提高刷写带宽 |
| `grm.anchor` | 102 | 写 | 否 | 接线：把下一条指令的效果写端接到上一条指令的每个落点上（`[A, 接线, B]`），任何程序可用；熔合芯片内置一条（FG19A 第 4.1 节、N43，申请 B4；用户否决通用接线时删除本行，改用 FG19A 第 4.4 节方案 C） |
| `grm.mod.homing` | 110 | 写 | 否 | 弹道转向寻的（真的转弯，不是减伤） |
| `grm.mod.pierce` | 111 | 写 | 否 | 穿过目标继续飞 |
| `grm.mod.bounce` | 112 | 写 | 否 | 撞单位 / 障碍 / 残骸后反弹 |
| `grm.mod.chain` | 113 | 写 | 否 | 命中后连锁跳向下一个目标 |
| `grm.mod.multi` | 114 | 写 | 否 | 一次出手变多份载荷（弹丸、余击、无人机） |
| `grm.mod.return` | 115 | 写 | 否 | 飞回 / 回拉 |
| `grm.mod.orbit` | 116 | 写 | 否 | 绕行 / 环扫 |
| `grm.mod.lob` | 117 | 写 | 否 | 抛射越障 |
| `grm.mod.drift` | 118 | 写 | 否 | 随机侧偏弹道 |
| `grm.mod.size` | 120 | 写 | **是** | 体积 / 半径 |
| `grm.mod.armor` | 121 | 写 | **是** | 破甲 |
| `grm.mod.power` | 122 | 写 | **是** | 单发伤害 / 出手间隔 |
| `meta.repeat` | 200 | 写 | 否 | 复制：下游段每次结算执行两次 |
| `meta.loop` | 201 | 写 | 否 | 循环：载荷存续期间按周期反复执行下游段 |
| `meta.if` | 202 | 写 | 否 | 条件：读端为真才执行下游段 |
| `meta.random` | 203 | 写 | 否 | 随机：每次结算只执行下游段中随机一条 |
| `meta.reverse` | 204 | 写 | 否 | 反转：下游段顺序反转，段内场 / 位移写端取反 |
| `meta.defer` | 205 | 写 | 否 | 延后：下游段推迟若干秒执行 |

### 2.5 物质与能量端口

| 端口 | 码 | 名称 | 端口 | 码 | 名称 |
|---|---|---|---|---|---|
| `mat.oil` | 401 | 油 | `mat.fire` | 410 | 明火 |
| `mat.water` | 402 | 水 | `mat.smoke` | 411 | 烟 |
| `mat.coolant` | 403 | 冷却液 | `mat.steam` | 412 | 蒸汽 |
| `mat.cryo` | 404 | 液氮 | `mat.debris` | 413 | 金属碎屑 |
| `mat.acid` | 405 | 酸液 | `mat.dust` | 414 | 导电粉尘 |
| `mat.polymer` | 406 | 聚合胶 | `mat.ice` | 415 | 冰 |
| `mat.cured` | 407 | 固化胶块 | `mat.glass` | 416 | 玻化层 |
| `mat.molten` | 408 | 熔融金属 | `mat.sludge` | 417 | 污泥（玩家可见名；“化工”是 TERM-MIGRATION §6.7 禁用的阵营内部代号，2026-10-28 EMG1-DATA-01 改，FG19 / FG19A / FG19B 全文同步） |
| `mat.slag` | 409 | 冷渣 | | | |
| `en.heat` | 501 | 热 | `en.mag` | 503 | 磁化 |
| `en.elec` | 502 | 电 | `en.kinetic` | 504 | 动能 |

物质码 = 端口码 − 400（`mat.oil` 物质码 1……`mat.sludge` 物质码 17），内核与快照用物质码。

### 2.6 实体、属性、场、协同端口

| 端口 | 码 | 含义 |
|---|---|---|
| `ent.projectile` | 601 | 弹体（含子弹药，代号区分） |
| `ent.drone` | 602 | 无人机（含伴飞） |
| `ent.post` | 603 | 哨戒桩 |
| `ent.unit` | 604 | 单位（机器 / 敌人 / 炮塔 / 建筑） |
| `ent.wreck` | 605 | 残骸（新增实体，FGR-EMG-113） |
| `ent.fragment` | 606 | 破片（新增实体，FGR-EMG-114） |
| `prop.mass` | 620 | 质量 |
| `prop.conductive` | 621 | 导电 |
| `prop.flammable` | 622 | 可燃 |
| `prop.magnetic` | 623 | 磁性 |
| `prop.heat` | 624 | 当前热量：对本机取武器积热比例，对目标取热信号（FG19A 申请 A10） |
| `prop.charge` | 625 | 当前电荷 |
| `prop.integrity` | 626 | 结构完整度（剩余耐久比例） |
| `fld.pull` | 701 | 牵引场 |
| `fld.push` | 702 | 推斥场 |
| `fld.vortex` | 703 | 涡旋场 |
| `fld.magnet` | 704 | 磁场（只作用于有磁性的实体，按磁性加权） |
| `fld.deflect` | 705 | 偏折场（反射敌方弹体） |
| `fld.corona` | 706 | 电晕场（给穿过的载荷充电） |
| `sqd.relay` | 801 | 中继范围：读端带此 scope 时，中继范围内友机的事件也算本机事件 |

### 2.7 相态、底盘、地形、劫持、节拍端口

| 端口 | 码 | 含义 | 累积量 → 相态（`fg.TbPhaseRule`） |
|---|---|---|---|
| `phs.chill` / `phs.frozen` | 901 / 902 | 寒量 / 冻结 | 寒量满 → 冻结：不能移动、不能开火；受动能 → 碎裂 |
| `phs.overheat` / `phs.meltdown` | 903 / 904 | 积热 / 熔穿 | 单位结构积热满 → 熔穿：正面装甲失效并漏出熔融金属 |
| `phs.charge` / `phs.stun` | 905 / 906 | 电荷 / 麻痹 | 电荷满 → 麻痹 1 秒并放电 |
| `phs.corrode` / `phs.breach` | 907 / 908 | 腐蚀度 / 破甲 | 腐蚀度满 → 破甲：装甲脱落成碎屑、质量下降更易被推走（装甲清零为附带，FGR-EMG-101） |
| `phs.magnetize` / `phs.magnetized` | 909 / 910 | 磁化度 / 磁化 | 磁化度满 → 磁化：成为弱磁场源，吸附碎屑与弹体 |
| `phs.ignite` / `phs.burning` | 911 / 912 | 着火度 / 燃烧 | 着火度满 → 燃烧（持续伤害，向可燃物传热） |
| `phs.hack` / `phs.hijacked` | 913 / 914 | 入侵度 / 被劫持 | 入侵度满且阵亡 → 重启为己方（FGR-EMG-163） |
| `chs.ground` | 1001 | 着地（受地面层物质影响） | — |
| `chs.airborne` | 1002 | 离地（悬浮、飞行） | — |
| `chs.moving` | 1003 | 正在移动 | — |
| `chs.water` | 1004 | 在水面上 | — |
| `ter.obstacle` | 1101 | 障碍 / 墙体（撞击目标） | — |
| `ter.water` | 1102 | 水面 | — |
| `ter.cover` | 1103 | 掩体（残骸、固态斑块） | — |
| `ter.ground` | 1104 | 地面材质（泥土 / 混凝土 / 铁板 / 焦土 / 玻化地面 / 冻土 / 熔坑） | — |
| `hij.hack` | 1201 | 写入入侵度 | — |
| `hij.hijacked` | 1202 | 目标处于被劫持 | — |
| `hij.seized` | 1203 | 己方机器被夺控 / 信号核槽位被封锁 | — |
| `tmp.beat` | 1301 | 全局节拍（读端 `amount` = 周期拍数，`param2` = 相位） | — |
| `tmp.sync` | 1302 | 相位对齐（同机或中继组内 ≥2 条节拍指令同拍触发） | — |

事件端口 `evt.*`（码 300 + 事件码）见第 4 节表。

- 状态端口与事件端口的分工（防止同一件事两个端口）：`tmp.beat` 是 `evt.beat` 的“周期 / 相位读法”，只作 `sense` / `condition`；`hij.hijacked`、`hij.seized` 是状态，只作 `condition`；作 `trigger` 时一律读事件端口：节拍读 `evt.beat`，被劫持 / 夺控 / 封锁读 `evt.hijack` / `evt.seize`，结束读 `evt.release`。`en.kinetic` 等能量端口也不能作 `trigger`；“受动能冲击时”读 `evt.impact` 或 `evt.hit`（`Code` / `Value` 作动能阈值条件）。因此 FG19A 申请 A9 改为“节拍触发器读 `evt.beat`、相位用 `tmp.beat` condition”，不再豁免。

### 2.8 内容 ID 规则（不改旧 ID）

- 固件、组件、底盘、标签、反应的现有 ID 一律不改：`fw_*`、`fw_mix_*`、`gene_*`（`legacyId` 列）、`org_*`、`comp_*`、`func_*`、`struct_*`、`chassis_*`、`fg.TbStatusTag.id` 与位号、`reaction_*` 与 `StableKey`、Luban `cell/` 命名空间。依据：改 ID 会让固件库存、蓝图 `OrderedFirmwareIds`、信号核、图鉴记录失效（底稿 03 §6.3）。
- 新表行 ID：端口用 2.4～2.7 节；规则 `reaction_<英文短名>`（新行）；相态规则 `phase_<累积量名>`；底盘特性 `trait.<底盘短名>.<名>`；材质 `material.<名>`；场 × 载体规则 `fieldrule_<名>`。ID 一经登记永不复用。
- 预留底盘 ID（以 FG17-CHS-01 / FG18 落地 Story 为准，本文只预留）：`chassis_legged`（越野多足）、`chassis_air`（飞行）、`chassis_hull`（船体）。

### 2.9 规则产物封闭清单（FG19B 的 `product` 列只能用这些）

| 主结果类 | 码 | 产物 ID |
|---|---|---|
| S 生成场地物 | 1 | 任一 `mat.*`（新斑块或把原斑块转化为该物质） |
| T 改地形或通行 | 2 | `ter.block` 阻路（不可通行，可被打碎 / 融化）、`ter.bridge` 可通行桥面、`ter.cover` 挡弹掩体、`ter.slick` 湿滑地面、`ter.mark` 永久地面改变（阶段 4） |
| B 改目标行为 | 3 | `bhv.lockloss` 失锁、`bhv.overheat_stop` 过热停机、`bhv.stun` 麻痹、`bhv.freeze` 冻结定身、`bhv.stick` 粘住、`bhv.slow` 减速、`bhv.push` 推走、`bhv.hijack` 劫持（B 类产物必须改变目标行为，不得只是改承伤数值；破甲 / 穿甲不是 B 类产物，FGR-EMG-101） |
| P 改弹道拓扑 | 4 | `topo.arc` 电弧链跳、`topo.fragment` 破片飞散、`topo.reflect` 反射面、`topo.redirect` 弹道偏转、`topo.burst` 二次起爆、`topo.trail` 沿途拖出物质 |
| 附带（只能作 `side`） | — | `side.damage` 固定伤害；`side.mult` 伤害倍率，≤ `emg.react.side_mult_cap`（初值 1.25） |

---

## 3. 程序语法（通道 1、2）

### 3.1 现实约束

| 约束 | 现值 | 出处 |
|---|---|---|
| 机器固件槽 | 2 个，有序 | `GL/Campaign/Blueprint/BlueprintCircuitBoard.cs:98`（`FirmwareSlots` 固定 2） |
| 接入口配额 | 2 条（初值，`signal.uplink.quota`） | `GL/Campaign/Blueprint/UplinkCompiler.cs:131-146`；`FG01:75-78` |
| 信号核槽 | 初始 2，最多 5，有顺序（1 号优先） | `FG01:43-47`；`ProjectA_GDD.md:160` |
| 路径上限 | 4 条 | `GL/Campaign/Blueprint/BlueprintCircuitLayout.cs:20` |
| 现有插入点 | 机器固件插在每条路径链尾前；接入固件插在接入口那一格之后，按信号核槽序；接入口不在任何源→汇路径上则接入固件整体不生效 | `BlueprintCircuitCompiler.cs:219-243`、`:152-155` |
| 内核读法 | 扁平固件列表，与位置无关；次级打击一次性结算、不再触发读法 | `CombatSite.cs:751-766`；`Sim/Combat/CombatLogic.Reading.cs:314-490` |

### 3.2 推荐方案：槽位顺序即程序顺序的线性程序

**FGR-EMG-030 程序来源与顺序**
- 每把武器的程序 = 一条有序指令序列，顺序与现有编译链顺序一致：
  1. 接入时、且接入口在至少一条源→汇路径上：接入固件 `U1…Uq`（按 FGR-SIG-023 实际插入的那几条，信号核槽序）；
  2. 机器固件槽 `S1`、`S2`（空槽跳过）。
  - 即 `程序 = [U1…Uq, S1, S2]`；AI 驾驶、没有接入口或接入口不在路径上时 `程序 = [S1, S2]`。
  - 现有预览字段 `FirmwareIds` 的顺序与此相反（机器在前，ADR-EMG-001 事实 1.18）：编译器显式从 `UplinkFirmwareIds` 与 `FirmwareSlots` 组装，不读 `FirmwareIds`（ADR ②、第 7 节第 11 条；阶段 1 卡片“规格”点名本条）。
- 载体本身（8 号格主组件的输出）是程序的隐含末尾，所以全部指令都在根载荷“上游”。
- 路径不产生多份程序：多路径只继续影响芯片被动与 `TotalNormalizedDamage` 预览（`BlueprintCircuitCompiler.cs:268-271`），“是否经过接入口”只决定接入固件进不进程序。路径上限 4 不受影响。
- 不改蓝图存档结构：程序完全由现有 `OrderedFirmwareIds` 与信号核槽序推出（`GL/Campaign/CampaignRecords.cs:205-262`），只需升 `ContentVersionAtCompile` 让旧蓝图提示重编译（代码核实：原先没有比较点，EMG1-PRG-01 补上——`CampaignSaveService.CurrentContentVersion` 1 → 2，`BlueprintEditorService.IsCompiledOnOldContent` + 电路编辑器预览提示“基于已变化内容编译，请重新编译”；FG-GAP-170）。
- 玩法含义：接入的固件永远排在机器自己的固件前面。玩家把一条触发器放进信号核 1 号槽，接入后它会把机器自己的固件装进子弹药——接入改变的是整把武器的程序结构（P2）。

**FGR-EMG-031 程序树与节点分配（编译时，确定性）**
- 输入：指令序列 `I`（混合固件展开为两条，父 A 在前，FGR-EMG-044）。程序里有元程序“反转”时，编译器对正序、逆序两个序列各跑一遍下列步骤，得到两棵树（FGR-EMG-040）。
- 步骤：
  0. 单位级读端提升：读端是单位级事件（阵亡、被击、过热、冷却完成、接入、断开、拾取、夺控、归还；“归还”按 FG19A A3 补齐，EMG1-PRG-01 审查修复 2026-10-29）的指令先放进根节点，再处理其余指令；根满时被提升的指令记“溢出”（FG19A 申请 A3、A13）。
  1. `cur = 根节点`（0 代，容量 `C(0)`）。
  2. 依次取指令 `x`：
     - 若 `cur` 已满：沿父链回退到第一个未满的祖先；回到根仍满，则 `x` 记为“溢出”，不编译，继续下一条。
     - 把 `x` 放进 `cur`，`cur.used + 1`。
     - 若 `x` 是触发器：当 `cur.gen < 2` 时新建子节点（`gen + 1`，容量 `C(gen + 1)`，挂在 `x` 的触发事件上，份数 = `x` 的 `grm.trig.amount`），`cur = 子节点`；当 `cur.gen = 2` 时 `x` 照样占位，但不生成子节点，预览写“代际已满”。
  3. 全部放完后做继承（FGR-EMG-033）。
- 效果指令（物质、能量、相态、实体、事件写端）只挂在它所在的节点：该节点每次结算（命中、反弹、穿透、到期……按载体定义，FGR-EMG-035）执行一次，不传给子节点。
- 同一程序、同一内容版本必须得到相同的树与相同的编译签名（IC-REQ-010）。

**FGR-EMG-032 弹载容量逐代减半**
- `C0` = 机器固件槽数 + 接入口配额（现值 2 + 2 = 4）；`C(gen) = max(1, floor(C0 / 2^gen))`，现值即 4 → 2 → 1。
- 代际上限：子载荷最多到 2 代（0、1、2 共三层，对应事件链深度 3，FGR-EMG-064）。
- 继承来的指令同样占容量（FGR-EMG-033），这就是“少带几条程序换更多子弹药，还是少几枚但每枚都追踪穿透”的取舍。
- 配额或槽数将来变化时公式不变（FGR-EMG-039）。

**FGR-EMG-033 修饰的作用域与继承（程序刷写）**
- 修饰只作用于下游：位置 `i` 的修饰作用于它所在节点的载荷，并被**位置在 `i` 之后**的触发器放出的子节点（及其后代）继承。位置在子节点作用域之后的修饰不回溯影响该子节点。
- 子节点先放自己的下游指令；剩余容量再按“最近的祖先优先、同一祖先内按程序位置”补入继承的修饰；继承来的修饰对孙节点同样可再继承。装不下的继承修饰预览写“未刷写：<名>（子弹药容量已满）”。
- 默认只继承修饰。触发器与效果不继承，除非程序里有写 `grm.inherit` 的指令（集群协议类，FG19A 定）——这时触发器 / 效果也进入继承候选，仍受容量约束。
- 按写端判：被归为修饰的指令若另有效果写端（过载、电容蓄力、电弧、锁定缓存等），默认继承进子节点的只是它的 `grm.mod.*` 写端；效果写端只有在程序里有 `grm.inherit` 时才一并继承（FG19A 第 0.3 节口径 5、申请 A4）。
- 例（按本规则推导，仅示意，固件的正式声明以 FG19A 为准）：
  - `[寻的, 分裂, 分裂]`：根 = 寻的 + 分裂（命中放 3 份）；1 代 = 分裂（自己的）+ 寻的（继承），满；2 代 = 寻的（继承），满。结果：二级子母弹，每颗都转向寻的。
  - `[分裂, 漏油]`（AI 机器 2 槽即可）：根 = 分裂；1 代 = 漏油。结果：每颗子弹药落点各留一摊油。
  - `[延时引信, 贯穿, 漏油, 寻的]`：根 = 延时引信；1 代 = 贯穿 + 漏油，满；寻的回到根。结果：会寻的的母弹飞行中定时裂开，子弹药穿透并漏油；子弹药不寻的。

**FGR-EMG-034 触发器（触发器带载荷）**
- 一条触发固件恰好读 1 个事件端口（`role = trigger`），写 `grm.trig`。可作触发的事件见第 4 节表“可触发”列，最常用的含义：

| 事件 | 子载荷在哪放出 | 说明 |
|---|---|---|
| `evt.hit` 命中 | 命中点，指向 5 米内其他敌对单位，没有则径向 | 格斗 / 力场按本次出手的主目标只发一次 |
| `evt.timer` 定时 | 母载荷当前位置（飞行中空爆） | `param2` = 秒；格斗 / 力场从出手起算，在出手点放 |
| `evt.prox` 近炸 | 母载荷当前位置 | `param2` = 半径；只有程序里读它时内核才求值 |
| `evt.expire` 终结 | 母载荷结束处（落地、到期、被吸收；命中即结束的载荷在命中同一步也发，`Code` = 命中） | 布区为区域到期处；子母弹、漏油、酸液按“终结”排放依赖命中即结束也发（FG19A 申请 A8） |
| `evt.bounce` / `evt.pierce` | 反弹点 / 穿透点 | 每宿主最多触发 `emg.trig.max_per_host` 次 |
| `evt.kill` 击杀 | 阵亡者位置 | |
| `evt.death` 阵亡 | 本单位（或本无人机）阵亡处 | 自毁装药；只在根程序有意义 |
| `evt.hurt` 被击 | 本单位位置，朝向攻击者 | 反应式 |
| `evt.overheat` 过热 | 本单位位置 | |
| `evt.enter` 进场 | 进入的斑块 / 场中心 | |
- 上限：每次触发份数 ≤ `emg.trig.max_children`（4）；一次根出手衍生的载荷总数 ≤ `emg.tree.max_payloads`（16），按“同一因果链同时存活 ≤ 16”判定，超出的生成请求排队顺延（FGR-EMG-063），不丢（ADR-EMG-001 第 7 节第 6 条）。
- 子载荷的基础伤害 = 母载荷伤害 × `emg.sub.dmg_ratio`（0.5，与现 split 读法同值）。
- 母载荷仍按自己的程序结算；触发不消耗母载荷，除非事件本身就是母载荷结束（`evt.expire`、`evt.death`）。
- EMG4-FUZZ-01（2026-11-11，模糊测试器 #390 发现）：扩口的 `prop.mass` modify 写端（内核动词 Mass）原先没有内核执行点。现由内核在载荷出手时把本载荷质量 × 幅度（`CombatLogic.Grammar.cs` EmgMassMul / EmgInitFlight，记号 `EmgProjFlags.Massive`），命中比它轻的单位沿飞行方向撞退 1 米（EmgMassKnock，走 Displace：不可位移的不动）；穿透消耗、撞击动能同读这个质量。即时命中（不实体化）的出手没有载荷，不撞退；“命中动能 ×2”目前只经撞击 / 穿透读质量体现，单位命中伤害的动能不另乘（待用户复核）。
- EMG4-FUZZ-01（2026-11-11，模糊测试器 #321 发现）：命中即结束的终结（`evt.expire`，`Code` = 命中）在被击单位的位置放子载荷，子载荷与命中触发同口径不再撞那个被击单位（`CombatLogic.Trigger.cs` EmgQueueChildren 记 Other）；原先子载荷出生在被击单位体内、当步全部撞回它，挂在下面的定时永远到不了点。
- **EMG1-TRIG-01 已落地（2026-10-29）**：生产点按“宿主节点挂在该事件上的子节点”记待生成请求，总线分派唤起后在 5e 段先进先出生成（`Main/Sim/Combat/CombatLogic.Trigger.cs` `EmgEmitHosted` / `EmgResolvePending` / `StepEmgPending`）；命中触发第 k 份指向 5 米内第 k 近的其他敌对单位（治疗子弹药找己方），没有则从母载荷方向起径向均分；“被击”朝攻击者；格斗 / 力场只按主目标；份数上限、同链同时存活上限、链深 3 截止都在内核；弹体池 / 区域满时请求顺延不丢、生成时才计寿命。阶段 1 的排放类指令（`mat.*` 写端）经 `fg.TbPortCarrier` 映射到读法驻留区（半径 1.5 米、6 秒、沾染位，FG19A 第 0.3 节口径 3，`stageGate` 与声明同为 1，阶段 2 由 EMG2-MAT-01 改斑块；参数为临时值，由 FG15-BAL-01 重定）。区域（布区落区、子区）与回波按 ADR ③ 宿主五元组做事件宿主（DEBT-EMG1BUS01-03 核销）。自动验收：`FgEmgTriggerSelfCheck`（FGT-EMG-011 / 022 / 040）、`FgEmgBusSelfCheck` C2。

**FGR-EMG-035 子载荷的子形态与“结算”在 5 载体上的定义**

| 载体（组件例） | 根载荷 = | “一次结算” = | 子形态（`fg.TbSubPayload`，5 行） |
|---|---|---|---|
| 射弹（连射器、切割束、铸造重炮、维修束） | 每发出手：机器武器现为即时命中，程序需要飞行（弹道修饰或飞行中触发）时才实体化为弹体（ADR-EMG-001 ③：不改开火方式 `Mode`，只在武器上置 `SpawnFlight`，重炮 `Cannon` 的瞄准阶段不变），弹速、半径、寿命、是否抛射的初值以 FG19A 第 2.1.1 节为准，允许实体化的组件缺值时自检失败、不退回即时命中；不需要飞行的程序保持即时命中、行为逐字不变；光束按 `emg.trig.beam_interval`（0.5 秒）切成一段段载荷 | 每次命中（含穿透、反弹后的再命中）、到期 / 落地 | 子弹（小弹体，进弹体池，带代号）；维修束作用于友军，命中事件 `Code = heal` |
| 格斗（液压刺锤、推铲、旋刃环、拆解钳） | 每次挥击 | 每次挥击对扇形内每个单位各算一次命中，触发只按主目标一次 | 子弹（短射程余波，射程 3 米） |
| 无人机（蜂群无人机舱、哨戒桩） | 每架无人机 / 每根桩的每次开火 | 同射弹 | 子弹 |
| 力场（电晕场） | 每次脉冲 | 圈内每个单位各算一次命中，触发只按主目标一次 | 子区（小场脉冲） |
| 布区（喷洒器、震荡脉冲器） | 每块落区 | 每个区域节拍、到期 | 子区（子区域） |
- 无人机、哨戒桩本身是“发射者”，持有被刷写的程序（FGR-EMG-036）；它们的每次开火才是载荷。
- **EMG1-TRIG-01 已落地（2026-10-29）**：编译器判“需要飞行”且主组件 `flight = yes` 时热更层置 `SpawnFlight`（`CombatSite.ApplySpawnFlight`），即时 / 重炮在原当场结算那一刻生成根弹体、开火结果报“已发射”（`CombatFireResult.Launched`），命中致死才回报击毁；无人机每次开火同样实体化；缺值不退回即时命中（表校验 R27 + `FgChannelAdmissionSelfCheck` E）。**EMGR-TRIG-01 已落地（2026-11-13，DEBT-EMG1TRIG01-04）**：光束按 `emg.trig.beam_interval`（0.5 秒）切段——切割束武器冷却读 beam_interval，一段 = 一次出手 = 一枚载荷（命中注热每段照表 20），每段伤害与自身积热 × 段长 ÷ `combat.machine.attack_interval`（秒伤、每秒积热不变）；补给炮塔一段 = 一发补给（FGR-DEF-004“每发”，不按份额缩），每秒补给消耗约为切段前的 2.4 倍，数值交 FG15-BAL-01（FG-GAP-230）；编队攻击命令在内核出手处按武器光束标记改用同一间隔。主组件自身的命中注热（切割束每段 20）此前没有执行点，同卡由编译器编成内置指令（`EmgProgramCompiler.InnateHitInject`，FG-GAP-229）。敌方两种带切割束的寂听精英没有组装标签，武器按敌人表即时命中（每发有瞄准线预警），不切段。“装了需要飞行的固件后机器武器改为飞行弹体，只对相关程序生效”按推荐默认执行（2026-10-28，LANDING-PLAN 第 12 节 #8），待用户确认。

**FGR-EMG-036 持续实体的刷写带宽**
- 适用：无人机、伴飞无人机、哨戒桩、被劫持的敌机（FGR-EMG-163）、镜像体复制品（FGR-EMG-164）。
- 每台母机的刷写带宽 `FB = emg.flash.bandwidth`（初值 8）。每个存活的持续实体占用 = 它当前持有的指令条数。
- 新放出的实体：若已占用 + 本程序长度 > `FB`，则它的程序从末尾截断到刚好放得下（可截到 0 条 = 只有基础攻击）。已存在的实体不受影响。
- 距离衰减：实体离母机超过 `emg.flash.range`（8 米）后，每再远 `emg.flash.step`（4 米）失效末尾 1 条，回到范围内即恢复。
- 悬停读数显示“刷写 3 / 4 条（带宽已满）”“离母机过远，暂停 1 条”。
- **EMG1-FLASH-01 已落地（2026-10-29）**：条数 = 编译结果里不溢出的程序位置（混合固件计 2 条）；超出 8 米后每再远 4 米、不足一档按一档暂停末尾 1 条（12 米内暂停 1 条；“不足一档按一档”是实现取的口径，按推荐默认执行（2026-10-28），待用户确认），内核每 0.25 游戏秒重算（暂停不算、倍速按游戏秒）；暂停的指令仍占带宽（回到范围即恢复，不让出带宽给后放的）。实现为“变体武器表”：热更层在武器结算时按“只刷前 k 条”各登记一把变体武器（程序与旧读法一起截，截到 0 条 = 读法与没装固件相同），内核按持有条数查表（`CombatDrone.Active / Strip / Pause`，`CombatData.FlashHead / FlashMap`，快照格式 16 内追加）；占用量每次由存活实体求和，不另存计数。被劫持敌机、镜像复制品按同一入口汇总到各自母机（`CombatKernel.FlashUsed`），由 FG11-FAC-01 / EMG4 接。程序树预览按“一次放出的架数 × 带宽”预判截断。

**FGR-EMG-037 信号离开时的程序处置**
- 已发射的弹体、已生成的斑块与热量留在世界里，按发射时的程序走完（P2 + 通道 8，FGR-EMG-131）。
- 已放出的无人机 / 哨戒桩：核心固件指令在信号离开时从其程序里剥离（核心固件需要核心实时算力，`FG02:53-56`），常规指令保留到实体到期。
- 武器表重编译回本地程序，沿用 `FGR-SIG-032` 与“冷却跟信号、热量留机体”（`FG01:97-100`）。
- **EMG1-FLASH-01 已落地（2026-10-29）**：剥离核心按第 14 节 #9 推荐执行——按推荐默认执行（2026-10-28），待用户确认。`evt.unlink` 注入时（主动离开 / 切换 / 断链 / 静默夜 / 阵亡，不论程序是否监听）母机已放出的无人机 / 哨戒桩换到“去核心列表”上的同等前缀；剥离过的不再被母机开火续命，常规指令打到到期；程序里没有核心指令的持有条数不变，但同样不再续命（母机已回到本地程序，接入时那份打到到期为止）。炮塔接入没有 `evt.unlink`，信号离开炮塔（主动离开 / 静默夜 / 断电禁用 / 失去作用 / 换接到别的炮塔，`TurretUplink.Leave` 与换接）走同一个内核入口 `CombatKernel.FlashStrip`（修复轮 1 补）。在飞弹体持有发射时的程序下标照旧走完。

**FGR-EMG-038 编译预览与原因文本**
- 电路编辑器的双态预览（FGR-SIG-022）增加“程序树”视图：每个节点显示代号、容量占用（如 `2/2`）、挂的事件、继承来的修饰（另一种底色）、溢出 / 截断 / 代际已满 / 重复无效的指令，以及热量分项。
- 原因文本键（稳定、可本地化）：`emg.compile.overflow`、`emg.compile.gen_full`、`emg.compile.not_flashed`、`emg.compile.duplicate`、`emg.compile.flash_truncated`、`emg.compile.flash_range`。
- 另有两条同样进预览的原因（EMG1-UX-01 核实补记，2026-10-29）：`emg.compile.table_full`（地点程序表满、本次装配退回基础攻击与旧读法，DEBT-EMG1PRG01-01）与 `emg.compile.stale_content`（蓝图在旧内容版本下编译，ADR-EMG-001 ⑩）。八个键各有解决办法文本 `<键>.fix`；`flash_truncated`、`flash_range` 的产出方是 EMG1-FLASH-01，预览已按同一路径渲染（夹具验证）。实现：`EmgProgramTreeText`（Campaign/Emergence）+ `ProgramTreeView`（电路编辑器）；固件悬停 / 详情显示读写端口（`EmgProgramTreeText.PortsLine`，只读声明表）。
- 界面用 UI Toolkit；界面编号已在 FG13 界面编号表分配：程序树预览 = FGU-48，组合图鉴 = FGU-49（FGR-EMG-183），已回填卡片 EMG1-UX-01、EMG4-CODEX-01 的规格栏。

**FGR-EMG-039 槽位、配额、路径的评估结论**
- 阶段 1～2 不改任何数量：机器槽 2、配额 2、信号核 2～5、路径 4。理由：`C0 = 4` 恰好装下“1 个触发器 + 2 条 1 代 + 1 条 2 代”的满树；AI 机器 2 槽可跑“触发器 + 1 条子程序”，接入后 4 槽才是“你在的时候它是怪物”，保住 GDD §5.2 的两难。
- 待用户确认（第 14 节）：阶段 3 是否把机器槽提到 3（`C0` 随公式变 5，子代仍 2 → 1）；接入口配额是否随超控阵列等级提升（阶段 1 按推荐默认执行（2026-10-28），待用户确认：不随等级提升，`C0` 取 `signal.uplink.quota` 现值，EMG1-PRG-01）；信号核第 3～5 槽在配额 2 下的实际作用（待核实；EMG1-PRG-01 核实：超出配额的槽不插入、不进程序，FgEmgProgramSelfCheck F 段）。
- 不推荐“固件落格”（DESIGN §5.5 原案）：会改 `BlueprintCircuitBoard`、`BlueprintVersionRecord`、签名与编辑 UI（底稿 03 §11.3），而线性程序已能表达上下游。是否作为阶段 4 扩展，待用户确认。

### 3.3 混合固件与内核表示

**FGR-EMG-044 混合固件 = 一槽两指令（推荐，待用户确认）**
- 30 条混合固件（`fw_mix_*`，`tools/fgdata_fusion.py`）在程序里展开为两条指令：`mixA` 的声明在前、`mixB` 在后，**占 1 个槽、计 2 条容量**。
- 熔合的价值由此从“读法字段相加”变为“把两条程序压进一个槽”：AI 机器 2 槽也能跑 3～4 条指令的程序，代价是热量（两父相加，沿用现规则）与负载（较大值 + 1，`FG02:205`）。
- 落点接线（FG19A 第 4.1、4.2 节，N43；用户否决通用接线时按 2.4 节 `grm.anchor` 行处理）：通用语法指令“接线”（N43 `fw_anchorwire`，写 `grm.anchor`）写成 `[A, 接线, B]` 时，B 的效果写端除在节点结算点执行外，还在 A 的写端产生的每个落点上各执行一次（落点按 A 的写端口种类取，FG19A 第 4.2 节；B 的触发读端由落点事件替代，条件读端照常，修饰写端不接线）。任何程序可用，独立接线指令占 1 条容量；熔合 = 把 `[A, 接线, B]` 压进 1 槽，内置接线不另占容量。两者共用上限 `emg.fuse.anchor_max`（每次结算的落点数）与单价 `emg.fuse.anchor_heat`；每处接线编译期计 `emg.fuse.anchor_max` × `emg.fuse.anchor_heat`（初值 4 × 1）热量、预览分项显示，不按实际落点数计（ADR-EMG-001 ②、FGR-EMG-016）。是否接线只由程序里有没有接线决定，不看固件 ID 对（FGR-EMG-013）；N43 落表与接线执行随 EMG3-FUSE-01 交付（第 12 节），`[A, 接线, B]` 与对应熔合芯片的结果必须相同（FGT-EMG-054）。
- 混合固件不能再熔合（D-09，`ProjectA_GDD.md:500`）保留。
- 30 条配方表保留；线索来源从“具名反应触发次数”（FG05 FGR-RND-044）改为“两父的端口在同一条因果链里同现次数”。熔合去留与此定位待用户确认（第 14 节）；用户否决时本条作废，`FG02:200-209` 维持原状并另行处理。

**FGR-EMG-045 内核程序表示**
- 程序以只含值类型的“程序表”进 `Sim/Combat/`：节点数组（父节点、代号、触发事件码与参数、份数、首条指令下标、指令数、继承掩码）+ 指令数组（端口码、角色、幅度、副参数、载体实现下标）。武器表 `CombatWeapon` 增加程序下标；程序与武器表一样按完整字节去重（沿用 `CombatSite.WeaponIndex` / `CombatKernel.WeaponKey` 做法，底稿 03 §11.2）。
- 程序只在装配变化时编译（接入、离开、装配变更、冷却起止），不按帧（ADR-ARC-003 结论 2）。
- 弹体增加：代号、所在节点、剩余穿透、剩余反弹、沾染位、质量（FGR-EMG-111）。具体结构、`CombatConst.FormatVersion` 升级与旧快照默认值由 ADR-EMG-001 定。
- `CombatReading` 继续承担根节点的数值读法（双轨期，FGR-EMG-019）。

### 3.4 元程序（通道 2，阶段 3）

**FGR-EMG-040 六条元程序指令的精确语义**
- “下游段” = 同一节点内、元程序指令之后的全部指令（包括其中触发器放出的整棵子树）。

| 指令 | 何时生效 | 语义 | 对修饰 | 对触发器 / 效果 |
|---|---|---|---|---|
| `meta.repeat` 复制 | 运行时，每次结算 | 下游段再执行一次，间隔 `emg.meta.repeat_gap`（0.1 秒），同位置 | 不重复（幂等） | 触发器多放一组子载荷；效果多结算一次 |
| `meta.loop` 循环 | 运行时，宿主存续期间 | 每 `emg.meta.loop_period`（0.5 秒）执行一次下游段，直到宿主结束或达 `emg.meta.loop_max`（8 次） | 不重复 | 飞行中的弹体沿途周期执行（例：循环 + 漏油 = 沿途滴油；循环 + 触发器 = 飞行中布子弹药） |
| `meta.if` 条件 | 运行时，每次结算 | 本指令的读端（`role = condition`）为真才执行下游段，否则整段跳过 | 条件为假时下游修饰不生效 | 同左 |
| `meta.random` 随机 | 运行时，每次结算 | 从下游段中随机选 1 条执行，其余跳过；随机用内核无状态哈希（因果链、事件序号、地点种子，确定性，不进快照，ADR-EMG-001 ⑬） | 选中才生效 | 同左 |
| `meta.reverse` 反转 | 编译时出两棵树，运行时选用 | 编译期同时出正序、逆序两棵树（逆序树：下游段顺序反转，改变谁被哪个触发器装进子弹药；段内 `fld.pull`↔`fld.push`、`grm.mod.return` → 前冲，取反）；运行时按本指令的 `prop.heat` condition 读端（本机积热 ≥ 50%）用逆序树，否则用正序树；两棵树都计入编译签名（FG19A N07、申请 A7） | 位置改变 | 位置改变 |
| `meta.defer` 延后 | 运行时，每次结算 | 下游段推迟 `emg.meta.defer_seconds`（1 秒）执行：瞬时载荷在结算点执行，移动载荷在其当时位置执行 | 不受影响（修饰在发射时已写入） | 推迟执行 |
- 条件类可读的端口不限，常用：`evt.marked`（目标被标记）、`phs.*`（目标处于某相态）、`mat.*`（目标或自身站在某物质里）、`prop.integrity`（结构完整度低于幅度）、`prop.heat`（本机积热高于幅度）、`chs.*`（本机底盘状态）。

**FGR-EMG-041 优先级与嵌套**
- 编译期：先生成逆序序列（按程序位置从前往后做全部“反转”），再对正序、逆序两个序列各做节点分配与继承；没有“反转”时只有正序一棵树。
- 运行期，同一节点内多条元程序按程序位置从外到内嵌套：前面的元程序的下游段包含后面的元程序。求值顺序：条件 → 随机 → 复制 / 循环 → 延后。
- 例：`[若目标被标记(条件), 复制, 分裂]` = 命中已标记目标时，放两组子载荷。

**FGR-EMG-042 上限与代价**
- 每次结算的下游段执行次数（各层复制相乘）≤ `emg.meta.max_exec`（4）；循环次数 ≤ `emg.meta.loop_max`；一条链上累计延后 ≤ `emg.meta.defer_total_max`（3 秒）。超出部分不执行，预览写原因。
- 热量：复制段的热量 ×（执行次数 − 1）计入每发热量；循环段热量 × `emg.heat.loop_factor`（2）；随机段热量按段内指令热量平均值计；条件、反转、延后不加段热量，只计自身热量。
- 元程序本身占容量 1 条，也受准入（必须有感知类读端）。

**FGR-EMG-043 元程序在 5 载体上的读法**

| 指令 | 射弹 / 无人机 | 格斗 / 力场（瞬时） | 布区 |
|---|---|---|---|
| 复制 | 命中点 0.1 秒后再结算 | 出手点 0.1 秒后再结算 | 每个区域节拍再结算 |
| 循环 | 飞行中每 0.5 秒执行 | 在出手点留下“程序锚点”，`emg.meta.loop_anchor_seconds`（2 秒）内每 0.5 秒执行 | 区域存续期间每 0.5 秒执行（与区域节拍无关） |
| 条件 | 对命中目标 / 自身求值 | 对主目标 / 自身求值 | 对区域内首个单位 / 区域本身求值 |
| 随机 | 每发 | 每次出手 | 每个区域节拍 |
| 反转 | 编译期出两棵树、运行时按条件选用，全载体相同 | 同左 | 同左 |
| 延后 | 1 秒后在弹体当时位置；弹体已结束则在结束点 | 1 秒后在出手点 | 1 秒后在区域中心 |

- EMG3-META-01 落地口径（2026-11-05，按代码事实补记，FG-GAP-198，待用户复核）：
  - 随机的无状态哈希键 = 因果链、宿主稳定 ID、结算时刻（毫秒）、元程序序号、地点种子；不用事件序号，因为子弹药落点的效果与事件入队两处要算出同一个结果。
  - “出手点”统一按本次结算的结算点：出手事件 = 出手者出手时的位置（循环“程序锚点”就在这里），命中事件 = 命中点；复制在结算点再结算。
  - 延后：射弹 / 无人机（宿主是移动的弹体 / 无人机）1 秒后取宿主当时位置，宿主已结束取它的结束点（终结时的位置）；格斗 / 力场 / 不飞行的射弹 / 单位级事件（宿主是出手单位）在结算点；布区在区域中心（区域已结束也在中心）。
  - 格斗 / 力场一次出手对多个单位各算一次命中时，条件与随机都对主目标求值；副目标那几条命中的复制 / 延后只重放根节点效果，不重放触发器（触发只按主目标一次，FGR-EMG-034 / 035）。
  - 布区的条件：事件带单位时对它求值，否则对圈内第一个活着的敌对单位（按槽位，确定性）；`mat.*` 的“自身” = 区域中心所在的物质；`prop.heat` / `chs.*` 按出手者（DEBT-EMG3CHS01-02）。
  - 无人机的 [循环] 未接（放机时开循环、跟随无人机存续），见 DEBT-EMG3META01-02。

---

## 4. 战斗事件总线（通道 3）

### 4.1 事件清单

**FGR-EMG-060 事件清单（封闭，29 条；新增要改本表）**
- 内核新建事件枚举 `EmgEventKind`（byte，码 = 下表“码”），**不占用** `CombatEventKind` 的玩法事件段（`Sim/Combat/CombatTypes.cs:669-758`，0～21 已用、云端另占 22 起）。端口码 = 300 + 码。
- 数据字段见 FGR-EMG-061；“发出者”列：射 = 射弹，格 = 格斗，无 = 无人机 / 哨戒桩，场 = 力场，布 = 布区。“可触发”= 能作触发器 / 条件读端；“可发出”= 固件可直接写此事件端口。

| 码 | 端口 | 名称 | 何时发 | 带的数据 | 发出者 | 可触发 | 可发出 | 现有对应 |
|---|---|---|---|---|---|---|---|---|
| 1 | `evt.fire` | 发射 | 一次出手：射弹每发、格斗每次挥击、无人机舱每次放机及每架每次开火、力场每次脉冲、布区每次落区 | Unit=出手者，Src=武器 / 无人机，Pos，Dir，Node | 射格无场布；炮塔 | 是 | 否 | `Fired`(32，提示) |
| 2 | `evt.hit` | 命中 | 载荷对一个单位造成伤害或修复 | Src，Target，Pos，Value=伤害，Code=命中种类（直接 / 穿透后 / 反弹后 / 区域节拍 / 斑块 / 回波 / 连锁 / 修复），Node，HitIdx | 射格无场布；物质层 | 是 | 否 | `Damaged`(2)、`DamageRequest`(4)、`ProjectileHit`(40) |
| 3 | `evt.pierce` | 穿透 | 载荷穿过单位并继续 | Src，Target，Pos，Value2=剩余穿透 | 射格无 | 是 | 否 | 无 |
| 4 | `evt.bounce` | 反弹 | 载荷撞单位 / 障碍 / 残骸 / 反射面 / 偏折场后改向 | Src，Pos，Value / Value2=法线，Code=面（单位 / 障碍 / 残骸 / 物质 / 场） | 射无；场 | 是 | 否 | `Reflected`(45，仅偏折场) |
| 5 | `evt.split` | 分裂 | 触发器放出子载荷 | Node=父节点，Pos，Value=份数，Code=子代号 | 射格无场布 | 是 | 否 | 无 |
| 6 | `evt.expire` | 终结 | 载荷结束：弹体寿命到 / 落地 / 被吸收；区域、斑块到期；无人机、桩到期；脉冲结束；命中即结束的载荷在命中同一步也发（FG19A 申请 A8） | Src 种类，Pos，Code=原因（含“命中”） | 射格无场布；物质层 | 是 | 否 | 无（旧 `SimWorld` 才有 `ProjectileEnd`） |
| 7 | `evt.prox` | 近炸 | 载荷与最近敌对单位距离 ≤ 读端半径（按需求值） | Src，Target，Pos，Value=距离 | 射无（格 / 场 / 布按出手瞬间范围内有敌） | 是 | 否 | 无 |
| 8 | `evt.timer` | 定时 | 载荷存在满读端声明的秒数 | Src，Pos，Value=秒 | 射格无场布 | 是 | 否 | 无 |
| 9 | `evt.kill` | 击杀 | 伤害归属于本载荷 / 本单位的目标阵亡 | Killer，Victim，Pos，Value=溢出伤害，Code=阵亡者材质 | 射格无场布；物质层（归斑块 Owner） | 是 | 否 | `Killed`(1)、`TurretKill`(18)、`SiegeKilled`(20) 部分 |
| 10 | `evt.death` | 阵亡 | 单位自身阵亡（读者是阵亡者自己的程序） | Unit，Killer，Pos，Value=阵亡时积热 | 单位 | 是 | 否 | `Killed`(1) |
| 11 | `evt.hurt` | 被击 | 单位受到伤害 | Unit，Attacker，Value，Code=来源（近战 / 弹体 / 区域 / 斑块 / 场 / 撞击），Dir | 单位 | 是 | 否 | `Damaged`(2) |
| 12 | `evt.overheat` | 过热 | 武器积热首次越过过热阈值 | Unit，Value=积热 | 单位 | 是 | 否 | `Overheat`(35，提示) |
| 13 | `evt.cooled` | 冷却完成 | 过热后积热回落到阈值 × `emg.heat.cool_ratio`（0.5）以下 | Unit | 单位 | 是 | 否 | 无 |
| 14 | `evt.enter` | 进场 | 实体（单位 / 弹体 / 无人机机身；残骸不发，见 ADR-EMG-001 ④，EMGR-FIELD-01、FG-GAP-231）进入斑块或场（含静默阵营单位展开的偏折场，Other = 场源单位） | Entity，Patch / Field，Code=物质码或场端口码 | 物质层；场 | 是 | 否 | 无 |
| 15 | `evt.leave` | 离场 | 离开斑块或场 | 同上 | 物质层；场 | 是 | 否 | 无 |
| 16 | `evt.marked` | 被标记 | 单位被标记 | Unit，Marker，Value=秒 | 标记器；写此端口的固件 | 是 | **是** | `MachineMarked`(9，仅敌标己) |
| 17 | `evt.uplink` | 接入 | 信号进入机器 | Unit | 热更注入 | 是 | 否 | 内核无 |
| 18 | `evt.unlink` | 断开 | 信号离开（主动 / 切换 / 阵亡 / 断链 / 静默夜） | Unit，Code=原因 | 热更注入 | 是 | 否 | `LinkSevered`(21) 部分 |
| 19 | `evt.pickup` | 拾取 | 机器拾取掉落、废料或碎屑 | Unit，Code=物品类 | 热更注入；物质层（碎屑） | 是 | 否 | 无 |
| 20 | `evt.impact` | 撞击 | 被推动的实体以 ≥ `emg.impact.v_min`（4 米 / 秒）撞上障碍、残骸或另一实体 | Entity，Other，Pos，Value=速度，Value2=质量 | 实体层 | 是 | 否 | 无（`WallImpact` 标签无消费方） |
| 21 | `evt.push` | 位移 | 实体被击退 / 牵引 / 场推动超过 `emg.push.d_min`（0.5 米） | Entity，Pos，Value=距离，Code=原因端口码 | 格场布；场 | 是 | 否 | 无 |
| 22 | `evt.react` | 反应 | 一条通道规则结算；或连锁跳转按“只跳已标记”过滤确实跳到已标记目标（`reaction_marktag`，无规则行，FGR-EMG-084） | Code=规则计数槽下标（稳定键经 `EmgRuleKeyAt(Code)` 取），Value=累计次数，Pos，Unit / Patch | 物质层、相变层、场；连锁结算（`fw_marktag`，阶段 1） | 是 | 否 | `TagReaction`(42，提示) |
| 23 | `evt.phase` | 相变 | 单位或斑块相态 / 物质改变 | Entity / Patch，Code=新相，Code2=旧相 | 相变层 | 是 | 否 | 无可靠事件（云端 `Frozen` 是开火结果码 `CombatFireResult`，冻结通知是可丢的提示事件 `ClarityCue` Code 7，ADR-EMG-001 第 7 节第 1 条） |
| 24 | `evt.absorb` | 吸收 | 弹体被护盾、残骸、固态斑块吸收 | Absorber，Src，Pos，Value | 护盾、残骸、固态斑块 | 是 | 否 | `ShieldAbsorb`(43) |
| 25 | `evt.hijack` | 劫持 | 敌机被重启为己方 | Unit，Hijacker | 劫持层 | 是 | 否 | 无 |
| 26 | `evt.seize` | 夺控 | 己方机器被敌方夺控，或信号核槽位被封锁 | Unit 或槽号，Code=来源（信号幽灵 / 根权限 / 余烬主机） | 热更注入 | 是 | 否 | 无（FG10 / FG11 / FG09 各写各的） |
| 27 | `evt.release` | 归还 | 劫持、夺控、封锁结束 | Unit 或槽号，Code | 劫持层；热更注入 | 是 | 否 | 无 |
| 28 | `evt.beat` | 节拍 | 内核时间每 `emg.tempo.beat`（0.5 秒） | Value=拍序号 | 内核时钟 | 是（只作周期读端） | 否 | 无 |
| 29 | `evt.ping` | 信号脉冲 | 固件主动广播，中继范围内友机可读 | Unit，Pos，Code=频道（0～3，声明给出） | 写此端口的固件 | 是 | **是** | 无 |

### 4.2 结构、预算与顺延

**FGR-EMG-061 事件数据结构**
- 内核事件记录（只含值类型）：`Kind`、`Depth`（链深）、`Code`、`Code2`、`Unit`、`Other`、`Value`、`Value2`、`Pos`、`Node`、`Chain`（因果链 ID，FGR-EMG-180）、`Seq`（全站递增序号）。布局按 ADR-EMG-001 ④：每条 56 字节，`Code` / `Code2` 为 ushort（放得下规则下标与端口码）；实体一律用稳定 ID 而不是下标——弹体、斑块、无人机、残骸、场各加每地点单调发号的 `Id`，因为下标每步压实会变（ADR 第 7 节第 7 条）。
- 由事件引起的一切新事件、新斑块、新实体都继承 `Chain`。
- `Depth` 只在“事件触发的生成”上加 1：触发器放出的子载荷、事件驱动的规则产物（新斑块、新实体、相变效果）、破片。原地物质转化（油 → 明火、水 → 冰等同一块斑块的转化）、热交换、能量传导、斑块合并**不**增加 `Depth`，取来源 `Depth` 的最大值继承。物质蔓延的规模由每步规则结算上限、斑块容量与软上限约束（FGR-EMG-082、084），不靠链深截断——一排相连的油斑块可以整片烧完（FGR-EMG-092）。

**FGR-EMG-062 按需发事件**
- 内核按地点维护“监听掩码”：当前所有活跃程序与规则表里被读的事件码集合。没有人读的事件不入队（例如没有任何程序读 `evt.prox` 时不做近炸求值；没有读 `evt.hit` 区域节拍命中的程序时，区域节拍不发命中事件）。
- 掩码在程序表或规则表变化时重算（O(程序数 + 规则数)），不按帧。

**FGR-EMG-063 每步预算与顺延（不丢）**
- 内核每步（60 Hz 固定步）最多处理 `emg.bus.per_step`（初值 512）条事件；超出的按 `Seq` 先进先出留到下一步，进快照，**不丢弃**。
- 由此衍生的生成请求（子载荷、斑块、实体）在池满时同样排队顺延，生成时才开始计寿命；排队情况可在调试层与因果链里看到（“弹体池满，顺延 3 步”）。
- 队列容量 `emg.bus.capacity`（16384）。逼近容量视为设计缺陷：模糊测试器必须报告（FGR-EMG-221）；运行时最后保护是把同一步、同类、同源的事件合并为一条计数事件，仍不丢失计数。
- 同一步内的处理顺序只认 `Seq` 先进先出：一步内各段按内核固定步序、段内按下标入队，`Seq` 本身确定，不另做排序（ADR-EMG-001 ④、第 7 节第 14 条）；本步处理中新产生的事件追加到队尾，预算有剩就本步继续处理。总线 `Seq` 是自己的计数器，不与 `CombatEvent.Seq` 共用（FGR-EMG-213）。
- 不改变现有“玩法事件 64 / 步、超出顺延不丢；提示事件 24 / 步、超出丢弃”的口径（`tools/fgdata_combat.py:17`；`Sim/Combat/CombatKernel.cs:1280-1306`）。

**FGR-EMG-064 链深上限 = 代际 3**
- `Depth` 从 0（玩家 / AI 的一次出手、一次世界源排放）开始；处理 `Depth = 3` 的事件时不再生成新事件、新载荷、新斑块，计数 `EmgDepthCut` 并在因果链末端显示“链深已达上限”。原地物质转化、热交换、传导、合并不加链深，也不受此截断（FGR-EMG-061）。
- 子载荷代号（≤2）与链深（≤3）是两个独立上限：子弹药命中引起的物质反应仍可继续，直到链深 3。

**FGR-EMG-065 扇出与每宿主上限**
- 一条事件最多唤起 `emg.bus.max_fanout`（8）条监听指令 / 规则，按单位槽位序截断，被截断的计数。
- 每个载荷节点对同一事件码最多触发 `emg.trig.max_per_host`（3）次（穿透、反弹、近炸重复进入时）。

**FGR-EMG-066 热更层注入的事件**
- `evt.uplink`、`evt.unlink`、`evt.pickup`（热更拾取）、`evt.seize`、`evt.release`（夺控类）由热更层在两步之间经 `CombatSite` 调内核命令注入，O(1)，与现有即时调用同一做法（底稿 03 §4B）。
- 接入 / 断开已有广播：已核实（`SignalUplinkService.cs:1260`、`:1432`，ADR-EMG-001 第 7 节第 3 条），注入点挂在这两处广播上。

**FGR-EMG-067 与热更层的交接**
- 涌现结果交给热更层只用两种方式：
  1. 可靠计数：内核按规则 `StableKey`、端口、实体种类累加计数，并维护“本步有变化的规则下标”脏列表；热更层每步只读脏列表（与 FG2-FW-04 的“按可靠计数每步增量结算”同一做法，`FG02:196`）。
  2. 需要热更层改存档状态的少数结果（永久地面改变、劫持开始 / 结束、发现记录）走玩法事件，受 64 / 步预算、顺延不丢。
- 热更层每帧开销与敌人数、弹体数、斑块数无关。

**FGR-EMG-068 术语区分**
- “战斗事件总线”（本文，内核里每步排空的队列）与“事件导演”（FG10，轨道坠落、蠕虫、商队等世界事件）是两层东西。文本、代码命名、卡片里不得混用：内核侧统一用 `Emg` 前缀，事件导演沿用 FG10 命名。

---

## 5. 物质层（通道 4）、能量传导（通道 5）、相变（通道 9）

### 5.1 物质

**FGR-EMG-080 物质清单与属性（`fg.TbMatter`，17 行；数值在 FG19B）**
- 属性列（全部 0～1 的强度或布尔，数值由 FG19B 给）：`layer`（地面 / 气体）、`flammable` 可燃、`conductive` 导电、`cooling` 冷却、`corrosive` 腐蚀、`viscous` 粘滞（移动与弹体阻滞）、`obscure` 遮蔽（锁定 / 寻的失效）、`slippery` 湿滑（击退与转向加大）、`magnetic` 磁性、`solid` 固态（阻路 / 挡弹 / 可站立的桥面）、`reflective` 反射（弹体与光束反弹）、`lifetime` 存续秒、`spread` 扩散速度、`coatBit` 沾染时挂的状态位、`coatSeconds`；另加 FG19B §1.2 落表需要的列：`tempInit`、`fixedTemp`、`hp`、`quota`、`mergeOverlap`、`decayMode`、接触效果若干列、`emit`（燃烧排烟）、`pickup`（阶段 4 预留，阶段 2 填 0）、`pattern`（FG19B 第 9 节第 5 条）。
- 下表是定性锚点（高 / 中 / 低 / 无），FG19B 的数值不得与之方向相反：

| 物质 | 层 | 可燃 | 导电 | 冷却 | 腐蚀 | 粘滞 | 遮蔽 | 湿滑 | 磁性 | 固态 | 反射 | 现有来源 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 油 `mat.oil` | 地 | 高 | 无 | 无 | 无 | 低 | 无 | 高 | 无 | 否 | 否 | 漏油、管线泄漏液洼、油污爬行者油迹（origin） |
| 水 `mat.water` | 地 | 灭火 | 高 | 中 | 无 | 无 | 无 | 低 | 无 | 否 | 否 | 管线泄漏（水）、水面、船体取水 |
| 冷却液 `mat.coolant` | 地 | 灭火 | 中 | 高 | 无 | 无 | 无 | 低 | 无 | 否 | 否 | 冷却液、蔓延、冲击波、泄漏 |
| 液氮 `mat.cryo` | 地 | 无 | 无 | 极高 | 无 | 无 | 低 | 无 | 无 | 否 | 否 | 液氮、澄净液氮池（origin） |
| 酸液 `mat.acid` | 地 | 无 | 高 | 无 | 高 | 无 | 无 | 无 | 无 | 否 | 否 | 酸液、腐蚀弹头、泄漏、酸沼、酸液池（origin） |
| 聚合胶 `mat.polymer` | 地 | 中 | 无 | 无 | 无 | 高 | 无 | 无 | 无 | 否 | 否 | 粘合剂 |
| 固化胶块 `mat.cured` | 地 | 低 | 无 | 无 | 无 | — | 无 | 无 | 无 | 是（阻路 / 掩体） | 否 | 规则产物 |
| 熔融金属 `mat.molten` | 地 | 点燃源 | 高 | 无 | 中 | 中 | 无 | 无 | 中 | 否 | 否 | 熔穿相变、规则产物 |
| 冷渣 `mat.slag` | 地 | 无 | 中 | 无 | 无 | — | 无 | 无 | 高 | 是（低矮掩体） | 否 | 熔融冷却（规则产物）；铸造熔渣区（`SlagZones`）是熔渣**热区**，登记为 `en.heat` 世界源，不是冷渣来源（`SlagHeatService.cs:16-24`，FG19B §1.5、第 9 节第 10 条①） |
| 明火 `mat.fire` | 地 | — | 无 | — | 无 | 无 | 低 | 无 | 无 | 否 | 否 | 燃迹、过载、爆燃残留燃烧区 |
| 烟 `mat.smoke` | 气 | 无 | 无 | 无 | 无 | 无 | 高 | 无 | 无 | 否 | 否 | 燃烧产物 |
| 蒸汽 `mat.steam` | 气 | 无 | 低 | 无（带热） | 无 | 无 | 中 | 无 | 无 | 否 | 否 | 水 / 冷却液遇热 |
| 金属碎屑 `mat.debris` | 地 | 无 | 中 | 无 | 无 | 无 | 无 | 低 | 高 | 否 | 否 | 碎裂、残骸崩解、酸蚀金属 |
| 导电粉尘 `mat.dust` | 气 | 中（粉尘爆燃） | 中 | 无 | 无 | 无 | 低 | 无 | 低 | 否 | 否 | 曲射、牵引（现“扬尘”） |
| 冰 `mat.ice` | 地 | 无 | 无 | 中 | 无 | 无 | 无 | 高 | 无 | 是（可站立桥面，受动能碎） | 低 | 水 / 冷却液遇液氮 |
| 玻化层 `mat.glass` | 地 | 无 | 无 | 无 | 无 | 无 | 无 | 低 | 无 | 是（薄，可碎） | 高 | 粉尘遇火 |
| 污泥 `mat.sludge` | 地 | 低 | 低 | 无 | 低（持续伤害） | 中 | 无 | 无 | 无 | 否 | 否 | 子母弹污染坑（现“污染”） |
- 固件排放物质的题材口径（GDD §5.3“固件不凭空造出硬件”）：排放 = 机器自身储罐、散热管路、电池电解液、战斗部装药的外排；烟、蒸汽、碎屑、熔融金属、冰、玻化层、固化胶块只能由规则产生，不由固件凭空排放。

**FGR-EMG-081 承载形式：物质斑块（推荐；细节交 ADR-EMG-001）**
- 推荐把现有圆形区域列表（`CombatZone`，`Sim/Combat/CombatTypes.cs:329-357`）扩展为“物质斑块”，不建物质网格。每块：位置、半径、物质码、份量、温度、电荷、相态、Owner、因果链 ID、生成 / 到期时刻、层，以及耐久（固态斑块）、累计动能、标志（常驻不可变 / 被油覆盖 / 长期留存）、气体浓度（FG19B §1.4 第 7、11、12 条，第 9 节第 6 条）。
- 酸沼是**虚拟世界源**（ADR-EMG-001 ⑤、第 7 节第 15 条③）：按 FG19B §1.4 第 11 条是常驻 `mat.acid`、能通电 / 电解 / 固化 / 乳化，但不实体化为斑块、不占斑块容量、不进空间哈希，内核按“点是否在危害区内”查询；涉及酸沼的规则只在注入点 8 米内求值，接触伤害沿用现有酸沼参数，作用对象仍只有机器与敌人。
- 理由：
  1. 现成：区域列表已在 Burst 内核、确定性、进快照；“液洼遇火 → 燃烧区”已有整片反应通路（`CombatLogic.Reading.cs:1290-1372` `TryReactLeak`）。
  2. 战斗内核没有地形网格（底稿 03 §8），普通战斗不显示格子；网格按地图面积付内存与每步开销，斑块按数量付，数量有上限。
  3. 家园格网 `HomeGridMap` 在热更层（`GL/Campaign/Grid/HomeGridMap.cs:14-22`），不能进 Burst，只用于永久地面改变（FGR-EMG-153）。
- 斑块之间、斑块 × 单位的邻接查询走空间哈希（格边长 `emg.patch.hash_cell`，4 米），不做全表两两扫描（顺带偿还 DEBT-FG2FW02-06 的同类问题）。
- 读法区域（减速网、伤害脉冲、陷阱场地的伤害部分）保留为区域，不是物质。
- **EMG2-MAT-01 已落地（2026-11-01）**：斑块 = 追加物质字段的 `CombatZone`，放独立列表 `CombatData.Patches`（`Main/Sim/Combat/CombatTypes.Matter.cs`、`CombatLogic.Matter.cs`），恒中立；空间哈希沿用内核已有的 `EmgHash`（障碍 / 残骸 / 斑块同一张，格边长 4 米），斑块 × 单位、斑块 × 斑块、弹体 × 斑块三种查询共用；酸沼仍是虚拟世界源（`StepAcidMarsh`），不进 `Patches`、不占槽、不进哈希。17 种物质数值表 `fg.TbMatter`（数据源 `tools/cell_tables/fgdata_matter.py`），渲染按纹样（形状为主）+ 颜色区分（B15）。自检 `FgEmgMatterSelfCheck`。

**FGR-EMG-082 合并、容量与降级**
- 同物质、同层、重叠面积比 ≥ `emg.patch.merge_overlap`（0.5）的两块合并：份量相加，面积守恒求新半径，温度 / 电荷按份量加权，Owner 与因果链取份量大者并在链里记“合并”。
- 每地点上限 `emg.patch.capacity`（单地点最大 1024，与现有读法区域、场地区域上限分开计；实际值由热更层在地点载入 / 卸载时按世界级总上限 `emg.patch.world_capacity` 分摊，FGR-EMG-202）。其中划出世界源保留额 `emg.patch.reserve_world`（96，FG19B §8.1、第 9 节第 9 条），世界源（液洼、首领灌注等）不被战斗斑块挤掉；酸沼是虚拟世界源、不占槽（FGR-EMG-081），保留额里危害带那部分可回收。满了时：新斑块先并入最近的同物质斑块；仍不行则最早生成的同层斑块提前到期。降级都计数、在调试层可见，不静默。
- 斑块节拍 `emg.patch.tick`（0.25 秒）：结算物质 × 物质、物质 × 能量规则，扩散，衰减。每块按自带的下次节拍时刻 `NextTick` 错相，每步最多结算 `emg.patch.per_step`（69 块，FG19B §10），其余顺延到下一步优先结算；不按斑块下标轮转分桶（斑块会压实、合并，下标分桶会漏拍或重拍；ADR ⑤、第 7 节第 15 条①）。

- **EMG2-MAT-01 已落地（2026-11-01）**：合并（份量相加、面积守恒、Owner / 链取份量大者、因果链记“合并”）、软上限（FG19B §8.1）、总上限与世界源保留额、每步结算 69 块按 (`NextTick`, `Id`) 错相、每步生成 32 块顺延，降级全部计数并在调试层一行可见（`CombatSite.EmgPatchDebugLine`）。每地点容量按世界级总上限分摊（FGR-EMG-202）未做，登记 DEBT-EMG2MAT01-05。

**FGR-EMG-083 物质中立与沾染**
- 物质斑块不认阵营：己方、敌方、中立单位进去一样沾染、一样参与规则（提案 A“导电水洼，己方也会中”）。读法区域仍按现有阵营规则。
- 斑块对三类目标分开结算（ADR-EMG-001 ⑤、第 7 节第 17 条），**不得复用**现有中立区域分支（它跳过炮塔与建筑，ADR 事实 1.21）：单位（机器、敌人）在内核直接结算，外部血量单位按 FGR-EMG-113 合并请求；炮塔血量在内核，接触、传导、相变直接作用于炮塔；建筑、传送带、管线（血量在热更层）由内核把每步受到的物质伤害按建筑或格子聚合进有上限的脏列表，热更层只处理本步有变化的条目，O(本步受击建筑数)，不遍历斑块。
- 沾染：单位在斑块里时挂该物质的 `coatBit`（沿用现有状态位：燃烧 0、油污 1、浸湿 2、腐蚀 6、扬尘 12、污染 13、胶膜 14；新物质只占空位 26～29，FGR-EMG-020 第 5 条），离开后保留 `coatSeconds`。规则按沾染位判断（例：沾油的单位进明火 → 着火度猛增）。
- 弹体同样可沾染（穿过斑块或场，FGR-EMG-120），命中时把沾染带给目标。
- 友伤强度由 `emg.matter.friendly_scale`（初值 1.0 = 完全中立）控制，是否下调待用户确认（第 14 节）。（EMG2-RULE-01 取 1.0：按推荐默认执行（2026-10-30），待用户确认）
- **EMG2-MAT-01 已落地（2026-11-01）**：新沾染位按 26～29（霜冻 26、熔渣 27、碎屑 28、遮蔽 29），第 30 位留空；单位与炮塔在内核结算（沾染位自带状态效果 + `fg.TbMatter` 的 `contactDps` / `contactSlow` 补差，直接接触伤害走 `DamageFrom`、`evt.hurt` Code = 4），建筑 / 传送带 / 管线的聚合脏列表归 EMG2-MAT-02（DEBT-EMG2MAT01-02）；弹体穿过斑块挂沾染、命中带给目标，抛射弹在空中不碰地面层；离地单位不吃地面层。残骸崩解（满 256 让位 / 野外到期）改为原地生成 `mat.debris` 斑块（FGR-EMG-113）。

**FGR-EMG-084 表驱动：规则只写在端口 × 端口之间**
- 物质 × 物质、物质 × 能量、事件 × 物质、属性 × 场、相态 × 能量等全部写在 `fg.TbChannelRule`（字段见 FGR-EMG-020），按 `pairKind` 区分：`matter_matter`、`matter_energy`、`event_matter`、`phase_energy`、`prop_field`、`coat_matter`、`matter_entity`（物质 × 实体端口，如残骸在酸 / 污泥斑块里，FG19B W01、W02）。`coat_matter` 的 `b` 可以是物质端口、能量端口或另一个沾染位（单位层“沾染 × 能量”“沾染 × 沾染”，FG19B C01～C08、第 9 节第 2 条）。没有 `event_event` 取值：标记跳转不设规则行，由 FG19A `fw_marktag` 自己写的“只跳已标记”`grm.mod.chain` 承接，每次确实跳到已标记目标时发 `evt.react` 按稳定键 `reaction_marktag` 计入图鉴（FG19B §4.1 A1；FG19B 规则表共 61 行）。
  - 阶段 1 计数路径（`fw_marktag` 的 `stageGate` = 1，早于规则引擎 EMG2-RULE-01）：连锁动词（`grm.mod.chain`，EMG1-GRM-01）按“只跳已标记”过滤确实跳到已标记目标时入队 `evt.react`（`Code` = 计数槽下标，稳定键经 `CombatKernel.EmgRuleKeyAt(Code)` 取——ushort 放不下 32 位稳定键；2026-10-29 EMG1-CHAIN-01 修复轮统一口径）；内核按稳定键累加可靠计数并写进脏列表（FGR-EMG-067），热更层只读脏列表、沿用现有按 `StableKey` 的反应计数与首次触发记录（`ReactionFirstTriggers`）。交付卡 **EMG1-CHAIN-01**（可靠计数与脏列表；EMG1-BUS-01 的生产者清单把这一条指向它），验收并入 FGT-EMG-020 与 FGT-EMG-023。`fw_marktag` 走声明轨后，旧装配反应 `DetectMarkJump` 对同一武器不再结算跳转与计数（同一 owner 单轨，FGR-EMG-019），同一次跳转不得计两次；`MechanicalReactionCatalog` 的 ID 配对代码按 FGR-EMG-021 在阶段 2 删除。
- 内核只认端口码、物质码、阈值、产物码，不认规则名（与现有 `CombatReactionRule` 只认状态位同一原则，`CombatTypes.cs:129-148`）。规则上限由现在的 32（`CombatConst.MaxReactions`）扩到 `emg.rule.capacity`（256），扩容方式由 ADR-EMG-001 定。
- 一块斑块 / 一个单位同一时刻满足多条规则时，按 `priority` 只结算最小的一条，其余留给下一个节拍（沿用现规则，`FG02:142`）。

- **EMG2-RULE-01 已落地（2026-11-02）**：`fg.TbChannelRule` 61 行经 `EmgRuleCatalog` 编进内核（`CombatKernel.SetEmgRules`；超 `emg.rule.capacity` 256 行或码越界整表拒绝），按宿主物质码建优先级索引；阶段 2 结算 M / E / V（阶段 2）共 42 行，C / P / F / W 与阶段 4 的 V 行共 19 行只落表占容量（DEBT-EMG2RULE01-01）。规则容量与旧 `CombatConst.MaxReactions` 分开（旧标签反应保留到 EMG2-REACT-01 撤旧）。每次结算写因果链“规则”节点、按稳定键可靠计数，并发 `evt.react`（`Code` = 规则计数槽，宿主 = 斑块）。

**FGR-EMG-085 反应去倍率化**
- 每条规则的**主结果**必须是以下四类之一（2.9 节产物清单）：S 生成场地物；T 改地形或通行；B 改目标行为；P 改弹道拓扑。
- 伤害只能作附带（`side`）：固定伤害，或倍率 ≤ `emg.react.side_mult_cap`（1.25）。不允许“只有倍率”的规则；倍率 < 1 的克制类改为行为或场地物结果（FG19B 定）。
- 规则可以带伴生产物 `params.by`（例：淬火同时生成冷渣与蒸汽），伴生同样只能取 2.9 节封闭清单；主结果类只由 `mainKind` 决定（FG19B 第 9 节第 3 条）。
- 自检 `FgChannelRuleShapeSelfCheck`：逐行断言 `mainKind ∈ {S,T,B,P}`、`product` 与 `params.by` 在封闭清单内、`side.mult ≤ cap`；B 类行的产物必须改变目标行为（失锁、过热停机、麻痹、冻结、粘住、减速、推走、劫持），不得只是改承伤数值（FG19B 第 9 节第 14 条）。不要求封闭清单里每个产物都被某行用到（`ter.slick`、`ter.cover` 由物质属性提供，FG19B 第 9 节第 12 条）。

**FGR-EMG-086 现有 16 条具名反应的改写约束**
- 保留 ID 与 `StableKey`（存档的反应计数、图鉴首触发按它记，`NamedReactionCatalog.cs:157`）；内核规则下标可以变，但不得进存档（底稿 03 §6.3：改顺序会让计数错位）。
- 提案 A 已定、FG19B 必须照做的 5 条（每条只有一个主结果类，附带的行为由相态规则或场 × 载体表产生，FG19B §4.1、第 9 节第 10 条③）：

| 现反应 | 改为 | 主结果 |
|---|---|---|
| 爆燃（燃烧 + 油污） | 保留：油斑块整片变明火燃烧区；作标杆 | S |
| 短路（浸湿 + 电击） | 导电水洼：水 / 冷却液斑块带电，站在里面的单位（含己方）被连锁电击；麻痹不是本行产物，由电荷累积到阈值后的相态规则 `phase_charge` 产生 | P（`topo.arc`） |
| 脆裂（冻结 + 动能） | 碎裂：冻结目标受动能后碎成破片向四周飞散（动能来源见 FGR-EMG-093，关闭 FG-GAP-052） | P（`topo.fragment`） |
| 蒸汽（燃烧 + 浸湿） | 烟幕：生成蒸汽斑块，区域内锁定与寻的失效，与标记类互相克制（关闭 FG-GAP-053 的一半）；失锁不是本行产物，由蒸汽的遮蔽属性经场 × 载体表产生（FG19B §5） | S（`mat.steam`） |
| 粘滞（腐蚀 + 胶膜） | 阻路：聚合胶遇酸固化为固化胶块，减速叠满成阻路 / 掩体（关闭 FG-GAP-053 的另一半） | T（`ter.block`） |
- 其余 11 条（电解、绝缘、热震、腐蚀灼烧、回路溶断、胶结、溶蚀、湮灭、玻化、淤塞、连锁锈蚀）的完整改写在 FG19B。“回收”配料（回路溶断、连锁锈蚀）随 `fw_reclaim` 改机制必须重定（第 11 节）。
- 跨阵营批次无 Story 承接（FG-GAP-054）随“首次发现即开放”（FGR-EMG-190）一并关闭。
- **EMG2-REACT-02 已落地（2026-11-03）**：其余 11 条按 FG19B 改写，`fg.TbReaction` 16 条 + 2 条装配全部 kind = `rule`；`FireReaction` 与 `ApplyStatus` 里的旧循环已删，`CombatReactionRule` 只剩旧档计数槽（旧档计数按稳定键并进涌现可靠计数）。电击改一次 `en.elec` 注入、爬行者爆燃降为附带、溶蚀 → 乳化（按推荐默认执行（2026-10-30），待用户确认）。验收：`FgEmgReact2SelfCheck`（FGT-EMG-030 全量、FGT-EMG-032 扩到 11 条）、`FgEmergenceFuzzSelfCheck` 规则可达。
- **EMG2-REACT-01 已落地（2026-11-02）**：5 条撤出旧 `CombatReactionRule` 表（`fg.TbReaction` kind = `rule`，ID / StableKey 不变），由规则表驱动：斑块层 E01 / E14 / E15 / M12 / M13 / M16 / P01 已生效，单位层 C01 / C02 / C03 / C06 本卡接上（`CombatLogic.React.cs` `EmgCoatReact`，op = coatspawn / coatarc / stick）；固化胶块 `fg.TbMatter` solid = 2（阻路），生成时圈内单位按 Id 升序推到边缘、之后不可进入、局部绕行、离地不受阻（ADR ⑯，`EmgBlockPushOut` / `EmgBlockClamp` / `EmgBlockAhead`）。玩家名按推荐默认执行（2026-10-30），待用户确认：脆裂 → 碎裂、粘滞 → 固化（“阻路”“烟幕”只作主结果描述）。蒸汽区域内的失锁由 EMG2-FLD-01 的场 × 载体表交付（本行产物只是蒸汽斑块）。

**FGR-EMG-087 现有区域迁入斑块**
- 阶段 2 把下列“像物质的区域”迁成斑块，先等价迁移（回归基线 FGJ-M6 火墙、FGJ-M10），再按新规则改写：读法驻留区（漏油、冷却液、液氮、酸液、粘合剂、蔓延、子母弹污染坑）、拖尾（燃迹）、管线泄漏液洼（`CombatLogic.Reading.cs:1218` `UpsertLeakZone`，热更对账 `GL/Campaign/Logistics/PipeLeakService.cs`）、反应残留燃烧区、云端喷淋池（`ZoneKindPool`）与油迹（`ZoneKindSlick`）、洗礼塔灌注流体（origin: `BaptismTowerBoss.cs:715-761`）。
- 云端澄净专属的“浸湿冲淡酸池、燃烧蒸干液氮池”（origin: `CombatTypes.cs:77-78`）收进 `fg.TbChannelRule`，删除专属代码分支。
- **EMG2-BOSS-01 已落地（2026-11-04）**：洗礼塔灌注 = 中立物质斑块，引发 = 向斑块注能（酸片盖 2 秒明火），规则表结算，预警圈仍是区域（FG19B §7 #9～#11）。首领灌注用新标志 `FlagReserved`：占世界源保留额、不合并、不被挤掉，但照常进规则、按 40 秒到期（代码事实：`FlagWorld` 不进规则，放不下 §7 #9 的玩家交互，FG19B §1.4 第 11 条已改）。塔的自保是落点外缘离塔心 ≥ `boss.clarity.fill_tower_clear`（4 米），阶段倍率不动。喷淋池 / 液氮池中立化同卡完成，物质友伤完全中立、寒抗 0.5 （按推荐默认执行（2026-10-30），待用户确认）。差异见 M10-BASELINE.md。
- 管线泄漏烧坏管线 / 传送带 / 建筑（`PipeLeakService.Burn`，`:646-690`）保留；热更层不遍历斑块，改读内核上报的燃烧格（ADR-EMG-001 ⑤：即 FGR-EMG-083 建筑受击聚合列表里来源为 `mat.fire` / 燃烧相态的条目，覆盖液洼来源与其他一切明火）。
- 等价迁移落地（EMG2-MAT-02，2026-11-02）：上列区域在斑块层开着时生成为“迁入斑块”（带迁入时的区域载荷，按原区域节拍代码结算，物质码按 FG19B §1.5“StatusMask → 物质码”映射；映射不了 / 斑块层满了照旧落区域），回归 FGJ-M6 火墙、管线泄漏遇火、FGJ-M10 与基线一致；“按新规则改写”（去载荷、走规则表与物质通用接触）归 EMG2-RULE-01 / REACT-02（DEBT-EMG2MAT02-03）。冲洗专属分支本阶段仍在、两表都看，改两行 `fg.TbChannelRule` 归 EMG2-RULE-01（DEBT-EMG2MAT02-01）。燃烧格 = 内核设施受击聚合列表（每步 ≤ 64 条、超出顺延）里液洼燃烧残留与 `structDps` > 0 的物质斑块条目；迁入的读法燃烧残留暂不烧产线（等价）。

- **EMG2-REACT-02 已落地（2026-11-03）**：`StepPoolWash` 已删，冲淡（M06 / M07）、蒸干（M18）走规则表；迁入斑块进规则 / 传导 / 桥接（接触仍按来源载荷，FG19B §1.5 §7），陷阱场地与无程序布区进斑块；酸沼通电、电解、固化、乳化、吸水落地。中立场地（洗礼塔）保持区域，归 EMG2-BOSS-01。差异见 M10-BASELINE.md。

**FGR-EMG-088 AI 避险教义**
- AI 驾驶的己方机器默认不主动站进会伤害自己的斑块（明火、酸液、带电水洼）；这是 AI 教义范围内的行为（FGR-BASE-020 例外第二种），可在战斗教义里关闭，界面写明“由教义触发：避开危险物质”。
- 避险只作用于教义自选的站位（追击、风筝、索敌走位）；玩家显式下达的移动 / 攻击移动路径不改写，只在路径会穿过危险斑块时给一次警告级提示（B08）。
- 实现落点（ADR-EMG-001 ⑯、第 7 节第 19 条）：在内核单位移动步里，把“有害斑块排斥力”叠加到教义自选站位的期望方向上，只查本单位周围空间哈希格里按有效抗性判为有害的斑块，不在热更层重新寻路；排斥动作写进因果链（B20）。玩家显式命令的路径不施加排斥力，按上一条只警告一次。
- 玩家接入的机器不受此教义约束。

- **EMG2-RULE-01 已落地（2026-11-02，按推荐默认执行，待用户确认）**：排斥力只叠加在内核守点教义（`CombatSiege.StepGuard`）的追击 / 回守点走位上（两个探点、只取侧向分量；`emg.avoid.margin` 1 米、`emg.avoid.weight` 1.5 为本卡新增初值），写因果链“教义”节点（界面“由教义触发：避开危险物质”）；玩家显式 Move / Attack 不改写，下令时路径穿过有害斑块发一次警告级通知 `hazard_path`；直控（接入）机器不受约束。教义开关已有内核单位标志与 `CombatSite.SetMachineHazardAvoid`，战斗教义界面开关归 FG15-UX-01（DEBT-EMG2RULE01-04）。

### 5.2 能量传导

**FGR-EMG-090 四种能量**
- `en.heat` 热：抬高斑块温度与单位积热。`en.elec` 电：给斑块与实体加电荷并沿导体传播。`en.mag` 磁化：抬高实体磁化度，沿磁性接触传播。`en.kinetic` 动能：每次命中按载体与伤害产生，不传播，只被相变与规则读取。
- 注入方式：固件写端（`role = inject`）、规则产物、世界源（明火持续放热、带电斑块放电）。

**FGR-EMG-091 传导图**
- 每 `emg.conduct.tick`（0.25 秒）对带能量的斑块 / 实体做一次有界传播：节点 = 导电（或导热、磁性）强度 ≥ 0.3 的斑块、残骸、冷渣、金属碎屑，以及站在其中的单位；边 = 重叠或接触（圆心距 ≤ 半径和）。
- 每跳衰减 × `emg.conduct.falloff`（0.7），最多 `emg.conduct.max_hops`（6）跳，低于 `emg.conduct.q_min` 停止；每个传导节拍的节点访问 ≤ `emg.conduct.max_visits`（256，FG19B §10），超出时剩余能量顺延到下一节拍（ADR-EMG-001 ⑥、⑬，第 7 节第 15 条②）。传到的单位得到电荷 / 热 / 磁化累积量，并按 FG19B 吃少量附带伤害。
- 连锁类修饰（`grm.mod.chain`）选目标时优先站在导电斑块里的单位（兑现 `fw_arcchain` 描述“沿湿面优先”）。

- **EMG2-RULE-01 已落地（2026-11-02）**：传导节拍相位 = 内核步序号 % 15（读档后不错拍，不新增快照字段，快照格式仍为 17）；电 BFS 起点按 Id 升序，接收量 = 来源 × 0.7 × 接收方导电，≤ 6 跳、每节拍访问 ≤ 256（超出顺延）；电荷规则（E14～E17）在 BFS 之后、衰减之前求值；常驻世界源与半径 > 8 米的斑块不做中继（DEBT-EMG2RULE01-05）。连锁修饰优先跳站在导电斑块里的单位。修复第 1 轮（2026-11-02）：站在导电斑块里的地面单位进传导图（斑块 → 单位分得 `unit_share` × 电荷 × (1 − 电抗)，单位 → 脚下斑块按普通一跳），“≤ 6 跳”为单节拍口径（跨节拍余电随 × 0.5 衰减收敛，FG19B §1.4 第 5 条口径注，待用户确认）；热交换、电、磁化各自另有访问预算，超出时按节拍序号轮转起点顺延（热交换预算已由 EMGR-RULE-01 于 2026-11-13 撤销：每拍所有热源都交换、都回落，见 FG19B §1.4 第 5 条）；AI 避险对没有链号的危险斑块另开一条链写教义来源，迁入斑块按区域阵营判有害。

**FGR-EMG-092 热：点燃、蒸发、过热停机**
- 可燃斑块温度 ≥ 点燃阈值 → 转为明火；水 / 冷却液温度 ≥ 沸点 → 部分转为蒸汽；熔融金属温度降到凝固点 → 冷渣。阈值在 `fg.TbPhaseRule` / `fg.TbChannelRule`。
- 对单位注入的热进入现有武器积热（单位 `Heat`）：敌人被持续加热会过热停火（`bhv.overheat_stop`），己方同样。另有结构积热累积量 `phs.overheat`（熔穿用，FGR-EMG-101），两者分开。
- 明火对相邻可燃斑块与站在其中的单位持续放热，形成“热传导引燃整片油区”。

- **EMG2-RULE-01 已落地（2026-11-02）**：热交换按 FG19B 第 1.4 节第 2、3 条；单位吃热进武器积热并按 `emg.heat.unit_gain`（0.02，本卡新增初值，待 FG15-BAL-01）记结构积热；环境 / 命中注入的热不把积热推过 2 × 过热阈值，没有过热阈值的武器只记结构积热（DEBT-EMG2RULE01-09）。敌我武器持续受热都会过热停火（物质中立）。

**FGR-EMG-093 动能（关闭脆裂无源问题）**
- 每次命中产生动能 = 伤害 × 载体动能系数（`fg.TbSubPayload` / `fg.TbEntityProfile` 列；格斗、重炮高，光束为 0）；撞击（`evt.impact`）产生动能 = 质量 × 速度的平方 × 系数。
- 动能不传播，只被读：冻结 → 碎裂；冰、玻化层、固化胶块受动能 → 碎成碎屑或破片。从此不需要任何固件挂“动能”标签（FG-GAP-052 的根因）。

- **EMG2-RULE-01 已落地（2026-11-02）**：动能来源 = 命中（伤害 × 载体系数）、实体撞击（质量 × 速度² × 系数）、射弹寿命到落地 / 抛射弹与破片落点、弹体撞障碍；落到所在的固态斑块累计，越过耐久由 E18～E20 结算（FG-GAP-052 前一半关闭）。弹体撞障碍的冲击伤害走 `DamageFrom(…, 撞击)`，`evt.impact` 载荷 = 速度 / 质量（第 20 行）。

### 5.3 相变

**FGR-EMG-100 累积量与阈值语义（`fg.TbPhaseRule`）**
- 每个累积量（2.7 节 7 个）在单位与斑块上都是浮点数，字段：`enter`（进入阈值）、`exit`（退出阈值，小于 enter）、`decay`（每秒衰减）、`cap`（上限，默认 enter × 1.5）、`minDwell`（最短停留秒）、`guard`（退出后免疫秒，防止永久冻结；沿用云端 `ThawGuardT` 做法）、`resistCol`（读 `fg.TbEntityProfile` 哪一列抗性）。
- 进入：累积量 ≥ enter 且不在免疫期 → 进入相态，发 `evt.phase`，施加相态效果。退出：累积量 < exit 且已停留 ≥ minDwell → 退出，进入免疫期。
- 现有状态叠层（每位最多 3 层，`CombatTypes.cs:95`）对“累积型”状态改由累积量表达；其余状态位的叠层规则不变。

**FGR-EMG-101 单位相态清单**

| 相态 | 效果（主结果类） | 退出方式 |
|---|---|---|
| 冻结 `phs.frozen` | 不能移动、不能开火（B `bhv.freeze`）；受动能 ≥ 阈值 → 碎裂（P）并立即退出 | 衰减或受热 |
| 熔穿 `phs.meltdown` | 正面装甲失效；身下生成熔融金属斑块（S） | 衰减 |
| 麻痹 `phs.stun` | 1 秒不能行动并向周围导体放电（B + P `topo.arc`） | 定时 |
| 破甲 `phs.breach` | 装甲脱落成金属碎屑（S `mat.debris`）+ 质量下降、被推 / 牵引 / 撞击的位移变大；装甲清零只作附带（不设 `bhv.breach` 产物，FG19B §3.3 `phase_corrode`） | 衰减 |
| 磁化 `phs.magnetized` | 成为弱磁场源，吸附碎屑、破片与弹体（P `topo.redirect`） | 衰减 |
| 燃烧 `phs.burning` | 持续伤害（附带），向相邻可燃物放热 | 衰减、进水 / 冷却液 |
| 被劫持 `phs.hijacked` | 见 FGR-EMG-163 | 定时 |
- 现“冻结 = 易伤 +25%”（`tools/fgdata_reading.py` 的 `STATUS_EFFECTS`）改为上表定身语义，属于机制改动，待用户确认（第 14 节）。**按推荐默认执行（2026-11-02），待用户确认**（EMG2-PHS-01）：`Frozen` 标签效果改为无（不再易伤），挂冻结标签 = 寒量 +0.3（`fg.TbPhaseRule.tagGain`）且不再留冻结位；冻结只由寒量满进入相态，头顶图标读相态块。
- 落地说明（EMG2-PHS-01，2026-11-02）：7 个累积量统一入口 `CombatLogic.EmgAddAcc`（免疫窗内 / 定时相态中不累积、× (1 − 有效抗性)、上限、越阈值当场进入），每步 `StepPhase`；云端 `CombatClarityUnit.Chill / FrozenT / ThawGuardT` 并入寒量 / 冻结 / 免疫窗（读 15 / 16 版快照映射），`PhsTA / PhsTB` 定为剩余秒倒计时。开火结果码新增 `Stunned`（麻痹），冻结仍是 `Frozen`。P01 碎裂、P02 热震在内核按相态 × 能量结算（只认弹体命中的动能；格斗 / 无人机的动能碎裂随 EMG2-REACT-02，见 DEBT-EMG2PHS01-01）；P03 熔穿过载随 EMG2-REACT-02。被劫持 `phs.hijacked` 只累积 / 衰减入侵度，阵亡判定属 EMG4-HIJ-01。
- EMG4-FUZZ-01（2026-11-11，模糊测试器 #313 / #410 发现）：熔穿中每 2 秒在身下漏出的熔融金属（及其原地冷成的熔渣，转化保留排放者）不给漏出它的单位回灌热（`CombatLogic.Rules.cs` EmgUnitEnergyTick 跳过本单位排放的这两种斑块）；原先回灌让结构积热永远降不到退出线、武器积热钉在 2 倍阈值，停火后撤也冷不下来。别的单位、别人排的熔融金属照常加热。豁免按斑块排放者判：本单位底盘拖带 / 推挤 / 履带拖印带出的熔融金属（排放者也记本单位）同样不给自己回灌热（待用户复核）。

**FGR-EMG-102 斑块相变（物质转化）**
- 斑块的相变就是物质转化，由 `fg.TbChannelRule` 的 S 类产物表达（水 → 冰、水 → 蒸汽、油 → 明火、熔融 → 冷渣、粉尘 + 明火 → 玻化层、聚合胶 + 酸 → 固化胶块）。完整清单在 FG19B。
- 固态斑块（冰、玻化层、固化胶块、冷渣）有耐久，受动能或高温破坏；破坏产物（碎屑、破片、水）由规则给出。
- 固态斑块 = 动态障碍圆（阶段 2，T 类产物 `ter.block` 的落点，ADR-EMG-001 ⑯、第 7 节第 19 条）：进空间哈希，单位移动与障碍圆同一套“推出 + 避让”逻辑；生成时把圈内单位按 `Id` 升序推到离圆心最近的边缘（确定性），之后不可进入，后续单位绕行；离地单位（`chs.airborne`）不受地面固态斑块阻挡。家园与有寻路镜像的地点只在固态斑块、熔坑、冻结桥生成或销毁时按覆盖格增量更新寻路镜像（内核到内核，不经热更层，改动进快照、读档后重放）；其余地点只做局部避让。熔坑、冻结桥属阶段 4（FGR-EMG-151、152）。

**FGR-EMG-103 抗性按属性，不按单位 ID**
- 精英、首领、阵营单位的抗性写在 `fg.TbEntityProfile` 的抗性列（寒、热、电、腐蚀、磁、入侵），作用于累积速度。云端澄净“免疫酸蚀位”（`ImmuneMask`，origin: `CombatLogic.Reading.cs:684`）改为“腐蚀抗性 = 1”的属性表达，内核实现可继续用免疫位（FGR-EMG-161）。

---

## 6. 实体统一（通道 6）

**FGR-EMG-110 实体种类**
- 内核里会受场、牵引、推力、能量影响的东西统一称实体，共 6 种：弹体（含子弹药，按代号区分）、无人机（含伴飞）、哨戒桩、单位（机器 / 敌人 / 炮塔 / 建筑，`CombatUnitKind`，`Sim/Combat/CombatTypes.cs:427`）、残骸（新增）、破片（新增）。
- 现状：单位已统一一套 SoA；弹体、无人机、区域、回波、护盾各自一套小结构，没有公共属性（底稿 03 §9）。本文不要求合并数据结构，只要求下条的公共属性块在每种实体上都有、语义一致。

**FGR-EMG-111 公共属性块（`fg.TbEntityProfile` 给默认值）**

| 属性 | 含义 | 被谁读 |
|---|---|---|
| 质量 | 受力后加速度 = 力 / 质量；撞击动能 | 场、击退、推铲、撞击 |
| 导电 | 是否进传导图（FGR-EMG-091） | 电 |
| 可燃 | 受热点燃的难易 | 热 |
| 磁性 | 磁场作用强度、磁化累积速度 | 磁场、磁化 |
| 热量 | 当前温度；单位另有武器积热（现有）与结构积热 | 寻的读热信号（`prop.heat`）、点燃、相变 |
| 电荷 | 当前电荷 | 麻痹、放电 |
| 结构完整度 | 剩余耐久比例（单位、残骸、固态斑块） | 处决、破坏 |
| 材质 | `material.steel` 钢 / `material.alloy` 合金 / `material.composite` 复合 / `material.ceramic` 陶瓷 / `material.glass` 玻璃 | 默认属性来源、击杀事件 `Code` |
| 抗性 | 寒、热、电、腐蚀、磁、入侵六列 | 相变累积速度（FGR-EMG-103） |
- 默认值（定性，数值在 FG19B）：

| 实体 | 质量 | 导电 | 可燃 | 磁性 | 备注 |
|---|---|---|---|---|---|
| 弹体 | 轻（重炮重） | 高（金属弹） | 低 | 高 | 子弹药质量 = 母弹 / 份数 |
| 无人机 | 轻 | 中 | 低 | 中 | 现状不吃伤害、不被选中，保持不变 |
| 哨戒桩 | 中 | 高 | 低 | 高 | 插地，不被场推动，可导电 |
| 单位 | 按底盘 / 敌人表 | 按材质 | 按材质 | 按材质 | 敌人行新增 `material` 列 |
| 残骸 | 原单位质量 | 按材质 | 按材质 | 按材质 | FGR-EMG-113 |
| 破片 | 极轻 | 高 | 无 | 高 | FGR-EMG-114 |

**FGR-EMG-112 场、牵引、推力对所有实体生效**
- 牵引、推斥、涡旋、磁场、击退、推铲对 6 种实体都生效，位移 = 力 / 质量（磁场再乘磁性）。推斥、牵引、涡旋场也推动气体层斑块，涡旋把粉尘聚浓（尘爆依赖它，FG19B 第 9 节第 4 条）。例：己方磁场把飞行中的弹体弯回来；推铲把残骸推成掩体或抛射物；牵引把敌人的弹吸进己方力场。（EMG2-FLD-01 修复轮落地：气体层斑块按 `fieldrule_force_unit` 的力推动、气体质量 = 份量；涡旋收紧云团回到初始半径使浓度回升，`CombatLogic.EmgFieldGas`）
- 单位位移沿用现有可位移判定（`CanDisplace`，`CombatLogic.Reading.cs:651`）；固定底盘与哨戒桩不位移（FGR-EMG-140 锚定）。
- 被推动的实体以 ≥ `emg.impact.v_min` 撞上障碍、残骸或其他实体时发 `evt.impact` 并产生动能（FGR-EMG-093），兑现“壁撞”描述（底稿 01 D-03）。
- 场对弹体的查询走空间哈希；同时活跃的场 ≤ `emg.field.capacity`（64）。

**FGR-EMG-113 残骸实体（新增）**
- 生成：机器、敌人、炮塔在战斗内核里阵亡时生成残骸（现在只留墓碑槽位，`Tombstones`）。建筑由热更层管理，不生成内核残骸。
- 外部血量单位（己方机器与首领的血量在热更层，ADR-EMG-001 ⑦、第 7 节第 18 条）：
  1. 阵亡只有一个入口：内核直接击杀与热更层同步血量判死两条路径都走同一个阵亡入口，由它生成残骸、发 `evt.death` / `evt.kill`；同一单位只处理一次，不漏生成、不重复生成。
  2. 击杀归属：内核为外部血量单位记最后一次伤害请求的攻击者与因果链，阵亡时击杀者取它，不再是 0。
  3. “直接击毁”（碎裂、湮灭、处决等不留残骸的结果）打外部血量单位时，内核不自行判死，改发一条带“不留残骸”标志的致死伤害请求，由热更层判死后回到阵亡入口；下一次血量同步不得把它“复活”。
  4. 同一外部血量单位一步内受到的斑块接触、传导、持续伤害合并为一条伤害请求（命中类伤害照旧逐条），不挤占玩法事件 64 / 步。
- 属性：质量 = 原单位质量；半径 = 原半径 × 0.9；耐久 = 原最大耐久 × `emg.wreck.hp_ratio`（0.5）；材质与热量继承阵亡时状态。
- 作用：
  1. 掩体：挡弹（弹体线段与残骸圆相交即被吸收，发 `evt.absorb`，扣残骸耐久），残骸背后的单位获得掩护。
  2. 通行：单位穿过残骸减速 × `emg.wreck.slow`（0.5），**不改寻路网格**（避免动态重建开销）。结论（EMGR-E2E-01，2026-11-16，按用户 2026-11-12 推荐默认执行，待用户确认）：残骸维持不作寻路障碍，只减速、挡弹；要改成寻路障碍需另开卡。
  3. 进传导图（导电材质）、可被点燃（可燃材质）、可被磁场吸动、可被推铲推动成抛射物。
- 存续：野外地点 `emg.wreck.seconds`（90 秒）后崩解为金属碎屑斑块；家园与前哨的残骸长期留存（FGR-EMG-150），直到被摧毁、被回收或被玩家工作单清除。
- 容量：每地点 `emg.wreck.capacity`（256）；满了时最早的残骸崩解为碎屑斑块（转化，不消失）。
- 与现有流程：远征战利品“残骸节点”、解析台“残骸”物品计数（`GL/Campaign/CampaignRecords.cs:877-880`）是另外的东西；己方机器阵亡后的现有回收流程与残骸实体的关系待核实，阶段 1 开工时对齐，不得出现“同一台机器的残骸被回收两次”。
- 进内核快照（FGR-EMG-211）。
- 可点燃落地（EMG2-PERSIST-01 修复轮，2026-11-03，数值是初值，待 FG15-BAL-01）：可燃 ≥ `emg.wreck.flammable_min`（0.3，复合 0.5 着；钢 0.1、合金 0.05 不着）的残骸，圆心在 ≥ `emg.wreck.ignite_temp`（180 度）的地面斑块里，或被导线 / 阵亡余热带到燃点，就开始烧：每秒掉 `MaxHp × emg.wreck.burn_rate（0.2）× 可燃`，脚下没有明火就起一块（半径 2 倍，盖到贴着的残骸和油，相邻的照常被引燃，计数 `WreckFires`），烧到耐久归零即被摧毁（无产物）；圆心在冷却类斑块（水、冷却液）里 = 浇灭。状态只有 `Temp`，已在快照里。
- 阶段 1 落地（EMG1-ENT-01，按推荐默认执行（2026-10-28），待用户确认）：满 256 或到期时先发崩解计数（`WrecksCapped` / `WrecksAged`，可见、不静默）并消失，“崩解为金属碎屑斑块”由 EMG2-MAT-01 交付（DEBT-EMG1ENT01-01，最迟 EMG-2 出口，FGT-EMG-037）；阶段 1 所有地点残骸都按 90 秒到期，家园 / 前哨长期留存由 EMG2-PERSIST-01 交付（DEBT-EMG1ENT01-02）。T5 已核实：己方机器阵亡的现有流程（`MachineRegistry.MarkDeadByLogicId`）只做黑匣子 / 数据包 / 遗产掉落与突袭损失记录，没有回收残骸或返还废料；突袭 `enemy_wreck` 物品堆只来自敌方攻城单位，与内核残骸无关；己方残骸的 `NoSalvage` 保持到 EMG2-RECL-01。

**FGR-EMG-114 破片实体（新增）**
- 由碎裂、固态斑块破坏、残骸被重击、触发器的破片类子形态生成；本质是弹体池里的一种短寿命弹体，固定按 2 代处理（不再执行程序），命中仍发 `evt.hit`（链深 + 1），可被磁场吸动、可沾染。
- 残骸参与的 `matter_entity` 规则条件可以同时读“残骸在斑块里的停留秒数”和“残骸本次受到的单次动能”（FG19B W02），不新增残骸累计动能字段；残骸重击（单次动能 ≥ 40）生成破片不变。
- 份数、伤害、射程在 FG19B；共享弹体池 4096（`CombatTypes.cs:1099`），池满按 FGR-EMG-063 顺延。

**FGR-EMG-115 回收修复改为“击毁回收废料修复”（读残骸）**
- `fw_reclaim` 的新机制（第 11 节第 7 行；声明由 FG19A 定）：读 `evt.kill`（本机击毁目标），写 `ent.wreck`（就地拆解该残骸）→ 残骸消失，按残骸质量换算的维修量修复本机，上限 `emg.reclaim.max_ratio`（本机最大耐久的 15%），每秒最多一次。修复己方机器（外部血量单位）时发修复请求（新玩法事件，与伤害请求对称），由热更层改记录血量，下一次血量同步不冲掉修复量（ADR-EMG-001 ⑦、第 7 节第 18 条）。
- 与拆解钳（`comp_claw`，“击毁多回收废料”文案，落地与否未核实）合并为同一条“拆解残骸”规则：拆解钳击毁时额外得到废料物品。
- 取舍：残骸留着是掩体，拆了是维修量。取代现“按伤害 20% 回血”（`Blood` 标签 leech，`CarrierReadings.cs:323、418-419`）。
- 阶段 2 落地（EMG2-RECL-01，按推荐默认执行（2026-11-03），待用户确认）：内核 `CombatLogic.Reclaim.cs`（读 evt.kill、写 ent.wreck，按残骸质量 × `emg.reclaim.hp_per_mass`（5）换算，≤ 15%、`emg.reclaim.interval` 1 秒、满耐久不拆）；己方机器发 HealRequest、热更层 `MachineRegistry.ApplyRepair` 改记录后同步；Blood 标签 effect 改 none，旧 leech 路径全部撤除。声明 `param2 > 0` = 修复（回收修复），`param2 = 0` = 只拆（拆解钳；额外废料沿用 FG8-LOOT-01 掉落加成）。拆解钳不修复；己方机器残骸维持 `NoSalvage`；部件声明暂不进程序（DEBT-EMG2RECL01-01）。

---

## 7. 其余通道（7、8、10、11、12、13）

### 7.1 场与载体互作（通道 7，阶段 2）

**FGR-EMG-120 穿过场 / 斑块的载荷被改写**
- 弹体、无人机子弹、破片穿过场或斑块时，按 `fg.TbFieldCarrierRule` 获得沾染或参数改变，命中时带给目标。规则方向（完整表在 FG19B）：
  - 穿过己方电晕场 → 带电，命中注入 `en.elec`；
  - 穿过冷却液 / 液氮雾 → 弹体降温：去掉带火沾染，已在出手时计过的热量不返还（FG19B §5、第 9 节第 10 条②），带寒，命中注入 `phs.chill`；
  - 穿过明火 → 带火，命中注入 `en.heat`；本身沾油的弹体会沿途拖出明火（`topo.trail`）；
  - 穿过烟 / 蒸汽 → 失锁，寻的修饰失效：烟 `emg.smoke.lockloss_seconds`（0.5 秒），蒸汽 0.3 秒（FG19B §5 `fieldrule_steam_payload`）；
  - 穿过磁场 → 弹道偏转（`topo.redirect`）；
  - 撞上玻化层 / 冰面等反射斑块 → 反弹（`topo.reflect`，发 `evt.bounce`）；
  - 穿过敌方偏折场 → 反射为对方弹体（沿用现有，`CombatLogic.cs:1591`）。
- 每发弹体每种沾染只记一次（幂等），沾染位进弹体结构（弹体沾染共 8 种，FG19B §3.2、第 9 节第 8 条；位宽由 ADR-EMG-001 ③ 定）。

**FGR-EMG-121 场改单位**
- 单位处于场内：电晕场持续加电荷；牵引 / 推斥 / 涡旋位移（按质量）；磁场按磁性吸引；冷雾持续加寒。规则同样在 `fg.TbFieldCarrierRule`（`target = 单位`，字段见 FGR-EMG-122，与 FG19B §5 一致）。

**FGR-EMG-122 表 `fg.TbFieldCarrierRule`**
- 字段：`id`（`fieldrule_<名>`）、`source`（场端口或物质端口）、`target`（载荷种类：弹体 / 无人机子弹 / 破片 / 单位）、`effect`（沾染位 / 参数 / 产物码）、`amount`、`once`（是否每载荷一次）、`faction`（`any` / `own` / `hostile`，指场的阵营与载荷阵营的关系）。由 FG19B 填。
- **EMG2-FLD-01 已落地（2026-11-03，按推荐默认执行，待用户确认）**：表按 FG19B 第 5 节 20 行落 `fg.TbFieldCarrierRule`，另加 `param`（副参数）、`factionAlt`（第二类目标破片 / 残骸的阵营关系）、`impl`（kernel / coat / deferred）三列，内核按行号读（与 `fg.TbPhaseRule` 同一做法，不认规则 ID）。活跃场 = `CombatData.Fields`（≤ `emg.field.capacity` 64，满额新场不生效、计数 `FieldsCapped` 可见），来源：声明轨 `fld.*` 写端（没有 trigger 读端的在命中 / 落点处展开，有 trigger 的在生效事件处展开；半径 = 声明幅度、存续 = 声明 param2）与部件场（主部件声明 `fld.*` spawn 且读法没有同效的击退 / 牵引时，每次出手续期一个持续场，电晕场）。场对单位 / 残骸 / 无人机按“速度 = 力 ÷ 质量（磁场 × 磁性）”位移，固定底盘、炮塔、结构、首领、哨戒桩不动，撞障碍按场速度结算 `evt.impact`；弹体穿场改速度 / 转向 / 带电 / 反射，穿斑块失锁（烟 0.5、蒸汽 0.3 秒）/ 去火 / 拖尾 / 玻化层与冰面反射（只限破片与带反弹修饰的弹体）。力的大小 FG19B 写“—”，取初值：单位 / 残骸 16、弹体 40（FG15-BAL-01 再调）。磁扫 F02 在磁场展开那一步结算。未结算行（油 / 粉尘遇火注热、聚合胶减速、单位遮蔽锁定、抛射落地再弹、冷渣低矮掩体）见 DEBT-EMG2FLD01-01 / 02。

### 7.2 跨机协同（通道 8，阶段 3）

**FGR-EMG-130 一台车的输出就是另一台车的输入**
- 斑块、残骸、能量、相态都是世界状态，任何机器的载荷都能读到别的机器留下的东西：A 车铺油、B 车点火、C 车用磁场把燃烧碎屑吸成火团。
- 归属：斑块与实体记 Owner 与因果链；跨机结果在因果链里同时显示各台机器（FGR-EMG-180），伤害归因按链平分（FGR-EMG-182）。

**FGR-EMG-131 信号离开后的留存**
- 信号离开机器后，该机器在信号期间留下的物质、热量、残骸、相态都留在世界里，按各自规则继续演化；已发射载荷按发射时程序走完（FGR-EMG-037）。热量留在机体沿用 FGR-SIG-033。

**FGR-EMG-132 信号中继转发（事件转发）**
- 装有信号中继（`struct_relay`）的机器，其程序里所有 `role = trigger` 且端口属于白名单（`evt.hit`、`evt.kill`、`evt.marked`、`evt.hurt`、`evt.bounce`、`evt.pierce`）的读端，自动获得 `sqd.relay` 作用域：中继范围 `emg.relay.range`（12 米）内友机的这些事件也算本机事件来触发。固件不需要、也不能自行声明 `sqd.relay`；它只由 `struct_relay` 的 scope 声明提供（FG19A §2.2 同此口径）。程序树预览在这些指令上标“可被中继转发”。例：装中继的 B 车带“命中时放电”，A 车每次命中，B 车也放电。
- 只转发事件，不转发程序：每台机器只运行自己装配的程序，“只有一道信号”不变（FG01 §3.1）。
- 限流：每台中继机器每秒最多转发触发 `emg.relay.per_second`（4）次；转发触发的热量记在执行方。
- 这是玩家显式装配的程序行为，界面显示“由中继转发：A 车命中”（FGR-BASE-020）。
- EMG3-SQD-01 落地口径（2026-11-05）：内核 `CombatLogic.Squad`；中继机器名单 `CombatData.Relays`（快照格式 18 内追加段 25：单位、计窗秒、本窗次数、累计转发 / 限流，不升 `FormatVersion`），热更层 `CombatSite.ApplyRelay` 按结构模块生效声明里的 `sqd.relay` scope 登记（不认模块 ID）。生产点（出手 / 弹体 / 单位事件，含没有程序的出手命中）产生白名单事件时只遍历中继机器（ADR ④），条件：活着、同阵营、不是事件源、与事件源（机器）距离 ≤ `emg.relay.range`、未过热、程序**根节点**有读这个事件的 trigger 读端；执行 = 执行方根节点只放行这几条指令（宿主 = 执行方、位置 = 原事件位置、链沿用原链且链深 + 1，事件源没开链时新开一条），每次执行积执行方一发的热量（`ShotHeat`，待用户复核）。限流按模拟秒计窗（同一 ⌊时间⌋ 内 ≤ `emg.relay.per_second`），多出来的记 `Dropped` 与链节点“中继限流”，中继机器悬停显示已转发 / 限流未转发次数。链深 3 截断兜底互为中继。验收 `FgEmgSquadSelfCheck` B～E、I～L。

**FGR-EMG-133 信号脉冲 `evt.ping`**
- 写 `evt.ping` 的固件在指定事件时广播一个频道（0～3）的脉冲；中继范围内读该频道的友机程序被触发。用于编排“一台标记、三台齐射”这类跨机连招，全部由玩家装配决定。
- EMG3-SQD-01 落地口径（2026-11-05）：`evt.ping` 写端（根节点与子弹药节点均可）在同一条指令的 trigger 读端生效时广播，频道 = 写端幅度取整夹到 0～3；接收者 = 与发出者同在一个中继组（某台活着的同阵营中继机器的中继范围内同时有两者）的友机，其根节点读 `evt.ping`、幅度 = 该频道的 trigger 读端被触发（脉冲点 = 事件位置，链深 + 1、执行方积一发热量）；不在任何中继组 = 只计广播、不送达。N30～N32 落表前没有表内写者，模糊测试器报“缺口（承接 EMG3-FW-02）”；验收 `FgEmgSquadSelfCheck` F。
- EMG3-FW-02 落表（2026-11-06，按推荐默认执行，待用户确认）：N30 击杀回传读 `ent.wreck` condition（击杀时本步在阵亡处生成了残骸才广播，否则不广播、不计广播）；N32 标记广播读 `prop.heat` sense 定脉冲点（被标记的敌对单位里积热最高的一个）；N31 中继应答的子载荷在脉冲点放出、朝那里最近的敌人；收听只在接收方根节点生效，程序树预览写频道、“本机没装中继模块”与“不在程序第一层”的原因（不报错）。验收 `FgEmgStage3FirmwareSelfCheck` D。修复轮（2026-11-06，待用户确认）：① N32 落表改广播 0 号频道（FG-GAP-202），正式固件即可装出“标记广播 → 中继应答”；② N30 的“留下残骸”按这次阵亡是否生成了残骸判（`evt.kill` Value2 = 1），与同装回收修复的指令顺序无关；③ N32 积热相同时优先本次被标记的目标，候选不含中立单位；④ 条件型 6 条（N01、N06、N30～N32、N42）× 5 载体 × 首位 / 末位的零死对见 `FgEmgStage3FirmwareSelfCheck` G；⑤ 无人机子弹不产生 `evt.marked`，N32 声明 carriers 去掉无人机（FG-GAP-204，同 FG-GAP-177 口径）。

### 7.3 底盘读法（通道 10，阶段 3）

**FGR-EMG-140 底盘特性表 `fg.TbChassisTrait`（8+1 车体共 9 条，2026-12-10 全量开放）**
- 特性按状态端口或载体类别生效，不按固件 ID。字段：`chassis`、`trait`、`appliesTo`（端口族 / 载体 / 物质层）、参数、文本键 `emg.trait.<短名>.name/.desc`。

| 车体（无前缀） | 内部 ID | 特性 ID | 名称 | 规则 | 状态端口 | 阶段 |
|---|---|---|---|---|---|---|
| 履带 | `chassis_track` | `trait.track.drag` | 碾压拖带 | 移动中经过地面层液体或明火斑块时，每走 `emg.trait.track.step`（1.5 米）从该斑块分出 `emg.trait.track.share`（0.1）份量，在身后生成同物质小斑块，连成一条线（燃烧区被拖成火线）；碾过冰、玻化层时注入动能使其碎裂 | `chs.ground`、`chs.moving` | 3 |
| 轮式 | `chassis_wheel` | `trait.wheel.tow` | 拖挂 | 在地面层斑块里停留 ≥ 1 秒后带走一块随车斑块（份量 `emg.trait.wheel.share` 0.3，半径上限 2 米），随车移动 `emg.trait.wheel.seconds`（12 秒）或驶入另一斑块时落下；同时最多 1 块 | `chs.ground`、`chs.moving` | 3 |
| 悬浮 | `chassis_hover` | `trait.hover.float` | 离地 | 不沾染地面层物质、不受地面层斑块伤害与相变累积、不触发地面层 `evt.enter`；气体层照常；可跨过燃烧区并带气垫排液推斥（`emg.trait.hover.step`/`push`） | `chs.airborne` | 3 |
| 固定基座 | `chassis_fixed` | `trait.fixed.anchor` | 锚定 | 沿用 FGR-FW-012 兼容表（相位推进器 `func_dash` 不兼容，斥力震波炮 `comp_shovel` 读作重型斥力炮，`CarrierReadings.cs`）；不受场与击退位移 | `chs.ground` | 3 |
| 六足 | `chassis_legged` | `trait.legged.stomp` | 震地 | 纯机械六足无轮，移动中每 `emg.trait.legged.step`（0.8 秒）对脚下发 `evt.impact`：冰与玻化层碎裂、液体斑块溅出小斑块（`emg.trait.legged.splash`）、扬起粉尘（`emg.trait.legged.dust`） | `chs.ground`、`chs.moving` | 3（已开放） |
| 飞行 | `chassis_air` | `trait.air.drop` | 空投 | 布区类落区与物质排放改为从空中投放：落点不受视线与地面通行限制，半径 × `emg.trait.air.radius`（0.6）；不沾染地面层并同步 `d.Clarity.Air` 走真 `IsAir` 空中层 | `chs.airborne` | 3（已开放） |
| 船体 | `chassis_hull` | `trait.hull.draw` | 取水 | 封闭破浪舰首重装旗舰；处于 `chs.water` 水域时启用泵水直冷——机体自然散热倍率提升至 **2.5×**（`emg.trait.hull.cool`），同时写 `mat.water` / `mat.coolant` 排放量 × `emg.trait.hull.amount`（1.5）；离水无效；水域遇 `en.elec` 导电易伤 | `chs.water` | 3（已开放） |
| 巨像 | `chassis_colossus` | `trait.colossus.brace` | 驻锄锚定 (`BraceDeploy`) | 停稳 `emg.trait.colossus.dwell` 后展开尾部液压驻锄：免疫场推拉与击退位移，并在身前立起双固态掩体（`ter.cover`、`cover_radius`/`cover_life`）；状态存稀疏 `EmgTraitRun` 段 22 | `chs.ground` | 3（已开放） |
| 掘进 | `chassis_burrow` | `trait.burrow.dive` | 潜地突袭 (`Burrow`) | 移动中潜入地下写 `chs.buried`（经 `IsTargetableForFoe()` 判对敌不可锁定，友方治疗/维修束保持可锁定）；停下破土震击注入动能 `en.kinetic` 并掀出金属碎屑 `mat.debris` | `chs.ground`、`chs.buried` | 3（已开放） |
- 2026-12-10 [ADR-OVR-001](../../../../production/design/full-game/adr/ADR-OVR-001-车体与组件全面重塑及去车头挂点.md) 已将 `fg.TbChassis` 9 款车体全部置为 `reserved=0` 开放，并按“泵水直冷散热 ×2.5 + 水/冷却液排放 ×1.5”统一船体口径。

**FGR-EMG-141 底盘状态端口**
- 底盘特性只做两件事：设置 `chs.*` 状态端口；在其 `appliesTo` 范围内改物质层 / 载体的结算。固件想“随底盘变化”只能读 `chs.*` 状态端口（例：“离地时……”），读不到底盘 ID——因此悬浮与飞行共享“离地”读法，新底盘不需要改任何固件。

- EMG3-CHS-01 落地口径（2026-11-05）及 **2026-12-10 ADR-OVR-001 扩充**：`chs.*` 内核按需派生（`CombatLogic.ChsMask`：离地 = 离地类特性或云端空中单位；着地 = 非离地；移动 = 本步位移 > 1 毫米；潜地 `chs.buried` = 稀疏 `EmgTraitRun` 潜地状态；水面 `chs.water` = 船体在水域网格时激活）。地面层物质（接触、沾染、相变累积、`evt.enter`、避险）一律读 `chs.airborne`；规则产物打单位（电弧放电、二次起爆、附带伤害，`EmgUnitsInCircle`）按产物来源斑块的层：地面层斑块排除离地，气体层斑块与场的湮灭爆发只排除空中单位。飞行车体 `EmgSetTrait` 将 `AirDrop` 同步至 `d.Clarity[i].Air`（使 `IsAir` 免于高频读取冷结构 `d.EmgUnit`，`CanHitAir` 对空中单位放行打同层空中目标）。冲刺（`func_dash` 相位推进器）在 2026-12-10 重塑为直控/移动/攻击三路触发 `StepDashPhaseMove` 穿怪折跃冲刺（单目标仅碰撞 1 次，走 `NavGridOps.Passable` + 障碍圆射线防穿墙），冻结/电麻痹/受控时不起冲。拖带/拖挂均含明火；悬停/固定锚定口径见 `CombatLogic.Chassis.cs`。

**FGR-EMG-142 全开放底盘接口与稀疏运行态（段 22）**
- 2026-11-05 EMG3-CHS-02 曾以 `reserved=1` 测试行验证六足/飞行/船体机制；**2026-12-10 全面重塑（ADR-OVR-001）后，全部 8+1 车体已在 `fg.TbChassis` 设 `reserved=0` 正式开放**，并新增巨像（`BraceDeploy`）与掘进（`Burrow`），共 9 条特性全面进模糊测试器与常规战局，同时严守 K1 预算（巨像/掘进状态放入稀疏 `EmgTraitRun` 段 22，不膨胀 `EmgUnitState` 108B 上限）。

### 7.4 地形与永久改变（通道 11）

现实：地形不可破坏；战斗内核看不到地形，只有障碍圆、寻路镜像与铸造炉渣区（`Sim/Combat/CombatData.cs:88,168-171`）；唯一改地形的现有写法是废墟拆完变空地（`GL/Campaign/Economy/ProductionService.cs:3078` 调 `HomeGridMap.SetTerrain`，`HomeGridMap.cs:444`）；家园格网有差异存档（底稿 03 §8）。因此分两段做。

**FGR-EMG-150 阶段 2：场地物长期留存与残骸掩体**
- 固态斑块（冰、玻化层、固化胶块、冷渣）与残骸在野外按各自寿命存在；在家园与前哨长期留存、进存档，直到被摧毁、融化、回收或被玩家工作单清除。
- 突袭打过的家园防线前沿会留下残骸墙、冷渣堆、固化胶块，下一次突袭仍在（“家园防线也吃这一套”）。它们挡弹、减速、可导电、可点燃，按第 5、6 节规则参与；物质对炮塔在内核结算、对建筑经聚合脏列表结算（FGR-EMG-083），不复用跳过炮塔 / 建筑的中立区域分支（ADR-EMG-001 第 7 节第 17 条）。
- 存档方式（ADR-EMG-001 ⑦、第 7 节第 9 条）：优先随该地点的内核快照进存档，不另开战役存档域；前提是家园 / 前哨地点内核全程常驻、不被销毁重建，阶段 2 开工时核实（ADR T1）；若会重建，改走 FGR-EMG-212 的战役存档新增字段（缺省为空、不升 schema）。
- 数量上限：每个家园 / 前哨地点长期留存的固态斑块 ≤ `emg.persist.patch_max`（128），残骸 ≤ `emg.wreck.capacity`；满了时最早的崩解为碎屑（可见、计数）。
- **EMG2-PERSIST-01 已落地（2026-11-03，第 14 节 #10 按推荐默认执行（2026-10-30），待用户确认）**：T1 核实结论见 ADR-EMG-001 待核实表：家园内核一局内常驻、随地点快照进存档（`CombatSites.WriteTo`；只有回主菜单 / 回滚才释放），己方前哨（FG8-OUT-01）没有独立内核，就是家园内核里的建筑群；铸造前哨 / 破碎都市是远征地点，每次派遣重建，只按野外寿命。所以长期留存走快照，不开战役存档域；`CombatConfig.EmgPersist` 由 `CombatSites.Open` 只给家园置位，判定无状态（固态 + 长期留存地点），不用标志位 `FlagPersist`。固态斑块除 128 总额外仍计入各自软上限（FG19B §8.1）；超额最早的崩解为碎屑（可见、`PersistCapped` 计数、信息级通知 `persist_collapsed`）；地点斑块总上限不挤长期留存固态。挡弹（FG19B 第 5 节 `fieldrule_solid_absorb`）在内核按端口结算，飞行弹体与即时命中同一口径，地点无关（`CombatLogic.Persist.cs`）。阻路斑块覆盖格按 FG19 第 5.3 节增量写寻路镜像；**与第 5.3 节“内核到内核”的差异**：战斗内核拿不到寻路内核对象，由热更层每步比较一次签名（O(1)）、变了才转发，逐格循环在 `NavKernel.SetDynamicBlocks`（Main/Sim）；覆盖格不进存档，读档后第一步由快照里的斑块重放。残骸按第 6 节“不改寻路网格”。

**FGR-EMG-151 阶段 4：冻结桥**
- 冰斑块覆盖在“水面”（`ter.water`）上时，地面单位可以通行；内核寻路镜像把冰覆盖区标为可通行，融化后恢复。同时最多 `emg.terrain.bridge_max`（8）座。
- 冰融化时桥上的单位：被推到最近的陆地，不阵亡（防软锁，B11）；飞行与悬浮不受影响。
- 2026-11-10 EMG4-TER-01 开工核对：水面地形仍未落地（战斗内核没有水面，`chs.water` 只由自检测试水域置位），冻结桥不开工，V08 保持 deferred。
- 依赖水面地形（FG18 海与空、DEBT-FG10BOSS01-02 湖面地形）；水面未落地前本条不开工，**随水面 Story（FG18-SEA-01）交付**：EMG4-TER-01 届时只交付熔坑，冻结桥登记 DEBT-EMG4TER01-01（条件性）承接到 FG18-SEA-01，FGJ-EMG-4 的冻结桥一步同时移出。（按推荐默认执行（2026-11-12），待用户确认（2026-11-16 开 M11 手续补记）：海与空 FG-M7S 暂不定，冻结桥挂 FG18-SEA-01，水面未落地时不进旅程；最迟 FG-M13 开工前再问（LANDING-PLAN 第 12 节 #13、#24））
- 按推荐默认执行（2026-11-19），待用户确认：FG-M13 开工（FG13-END-01）时用户仍未答复 LANDING-PLAN 第 12 节 #24——海与空 FG-M7S 继续“暂不定”，冻结桥挂 FG18-SEA-01，水面地形做了再进（DEBT-EMG4TER01-01 不变）。

**FGR-EMG-152 阶段 4：熔坑**
- 熔融金属或酸液在“可熔地面”（生成规则标记的工业铁板、混凝土楼板，`ter.ground`）上累积到阈值 → 熔坑：一块不可通行的小区域，寻路镜像更新，家园上不能建造。每地点 ≤ `emg.terrain.pit_max`（8）个。
- 熔坑可以被工作单填平（耗材料，B03 可取消）。
- **EMG4-TER-01 已落地（2026-11-10）**：“可熔地面”= `fg.TbGridTerrain` 新列 `meltable` = 1 的地形（目前只有废墟 `ruin`：坍塌的工业铁板 / 混凝土楼板），生成规则按种子铺出、任意种子成立；家园内核按寻路镜像里的世界生成参数逐格取生成地形码（与区块生成同一个纯函数），玩家改过地形的格（拆完的废墟变空地等）由热更层按当前地形写逐格覆盖、优先于生成采样（修复轮 1），远征 / 室内地点由热更层把生成内容里的可熔格写成圆（派生量，不进快照）。V06（熔融金属凝固 / 淬火 = 原地相变）与 V07（酸到期）op = `meltpit`，转化前 / 到期时的份量记进合并半径 `emg.terrain.pit_gather` 内的累计点（熔融金属与酸分开记），某种份量到规则阈值（30 / 40）在加权位置形成半径 `emg.terrain.pit_radius` 的熔坑；已有熔坑附近不再累计；满 `emg.terrain.pit_max` 不生效、计数并发信息级通知 `pit_capped`。熔坑：地面单位不可进入（生成时推出、之后与阻路斑块同一套绕行），离地不受影响；家园寻路镜像随阻路集合签名增量更新（与 EMG2-PERSIST-01 同一条转发通道，差异同 FGR-EMG-154 那条）；家园建造校验 `GridBlockReason.MeltPit`（新放置、搬迁、挪规划、旋转新占的格与传送带 / 管线件逐格都拦；这座建筑现在就占着的格放行，已有建筑不受影响）；“清除场地物”工作单填平（`SitePersistService` 目标种类 `k:`，预留 `emg.persist.clear_scrap`、取消全额返还（点一格命中的全都已有单子 = 整组取消，熔坑与盖在上面的冷渣一起退）、堵路警告同口径）。全部事件驱动，没有每步遍历。快照 20 内追加段 28～30（只在有熔坑状态时写，FormatVersion 不升）。自检 `FgEmgTerrainSelfCheck`。

**FGR-EMG-153 阶段 4：战痕写入家园格网**
- 家园与前哨（`HomeGridMap` 覆盖的表面）上，长时间燃烧、玻化、冻结、熔坑等结果按格写入地面材质（焦土 / 玻化地面 / 冻土 / 熔坑），走现有差异存档；下一场战斗载入该地点时，这些地面材质转为长期斑块或寻路标记。（按推荐默认执行（2026-11-16），待用户确认：冰化、玻化层碎了以后留下的玻化地面 / 冻土只作战痕外观（叠加层颜色 + 悬停），不加减速、导电等机制；焦土（点燃阈值下调）与熔坑（不可建不可走）照现有效果（DEBT-EMG4TER02-03 已按此关闭；LANDING-PLAN 第 12 节 #26））
- 写入只在战斗内核发出的“地面标记”玩法事件上进行（受 64 / 步预算，顺延不丢），热更层 O(本次标记数)，不按帧扫描。每地点 ≤ `emg.terrain.marks_max`（64）处，超出时合并相邻标记。
- 远征区域是否同样由 `HomeGridMap` 承载：待核实；不承载的区域只做阶段 2 的长期留存。
- 新地面材质字节值必须登记进地形层的取值表，旧档读到未登记值按“原生成值”处理并记 Error（防坏档）。
- **EMG4-TER-02 已落地（2026-11-10）**：远征区域核实结论（第 14 节 #15）——铸造前哨 / 破碎都市 / 室内场地是远征地点，每次派遣重建内核、不在 `HomeGridMap` 上（EMG2-PERSIST-01 T1 核实同一结论），所以只有家园与己方前哨（家园内核里的建筑群）写格网，远征地点内核不发地面标记、只按野外寿命。“地形层取值表” = `fg.TbGridTerrain`：只追加 4 行 `scorched` 7 / `glazed` 8 / `frozen` 9 / `meltpit` 10（数据源 `tools/cell_tables/fgdata_grid.py`），世界生成从不产出这四个值；读档时 `HomeGridMap.SetSavedDiffs` 把表外地形字节按生成值处理（去掉该格地形位、污染位照留）并记 Error。地面标记 = `CombatEventKind.GroundMark`（玩法码 29，每步 ≤ 64、顺延不丢），来源：V03 焦土（op `scorch`：家园明火到期时把烧过的秒数记进合并半径 `emg.terrain.pit_gather` 内的累计点，满 20 秒成一处；累计点进快照 20 内追加段 31）、长期留存玻化层 / 冰生成（玻化地面 / 冻土）、熔坑成坑（熔坑）。热更层 `GroundMarkService` 每条 O(覆盖格数 + 战痕数)：焦土 / 玻化地面 / 冻土只盖空地，熔坑只盖空地与可熔地面，建筑 / 传送带 / 管线占着的格与资源点、悬崖、水源不改；同种同一处并进原记录，满 `emg.terrain.marks_max` 并进最近的同种（外接圆 ≤ 8 米）。“一处战痕”的索引存战役存档 `WorldGenState.GroundMarks`（新增字段缺省为空，不升 schema）。下次载入：格网差异还原地面材质；熔坑地形不可建、寻路镜像不可通行；焦土写回内核焦土圈，圈里可燃斑块点燃阈值下调 `emg.terrain.scorch_ignite`（40 度，V03 附带效果）；玻化地面 / 冻土只作战痕记录（可建可走，不重建斑块，见证据待用户复核）。清除：建造模式“清除场地物”目标种类 `g:`，完工这一处回到空地；熔坑战痕与内核熔坑互相连带填平，清除列表里有内核熔坑时只出 `k:` 一张。悬停写明是什么、有什么影响、怎么清除。自检 `FgEmgGroundMarkSelfCheck`。 修复轮 1（2026-11-10）：堵路警告（FGR-EMG-154 / B11）把格网熔坑算作留存物——没有内核熔坑代表的熔坑战痕参与归因（目标 `g:`），基线泛洪假设熔坑地形格不在（填平后回空地），熔坑单独封死唯一通路照样报警；清玻化层 / 冰斑块（`p:`）连带清同处的玻化地面 / 冻土战痕；写格同样跳过传送带 / 管线格；家园可熔覆盖只写可熔性与生成基线不同的格。玻化地面 / 冻土无玩法效果登记 DEBT-EMG4TER02-03（待用户复核）。

**FGR-EMG-154 清除与保底**
- 玩家可以对家园 / 前哨的残骸、固态斑块、熔坑、战痕下达清除工作单（沿用工作单与优先级，FG04）；清除前可取消，取消全额返还预留材料（B03）。
- 软锁保底：任何永久改变若堵死家园与核心、仓库、出入口之间唯一通路，系统发警告通知并在地图上标出位置与清除办法（B06、B11）。
- **EMG2-PERSIST-01 已落地（2026-11-03，残骸与固态斑块部分；熔坑、战痕随阶段 4）**：建造模式“清除场地物”点一件或拖框下工作单（`SitePersistService`，复用 Salvage 种类与工作优先级），开单从家园库存预留废料 `emg.persist.clear_scrap`（2），完工才消耗；取消或目标先没了全额返还；库存不够时有多少留多少、照样开单（B11，堵路不能因没料清不掉，按推荐默认执行，待用户确认）。堵路警告：每 `eco.softlock.reach_check_seconds` 且留存物或建筑变过时做一次 Burst 泛洪，从归还核心到每座仓库外一圈与家园外框；**“出入口”没有现成定义（世界按种子生成、家园没有门），取“核心与全部仓库外接矩形 + `nav.preview_margin_cells`”的外框**（FG-GAP-191）；只有两侧都碰得到某件留存物才算它堵的，地形 / 建筑造成的不报。残骸算堵只发警告（单位仍可减速穿过），寻路镜像不变。警告级通知 `persist_blocked` + 告警栏可定位。

### 7.5 敌方与劫持（通道 12）

**FGR-EMG-160 敌人用同一套程序**
- 敌方单位的武器、行为读法与玩家同一套编译器、同一套规则表（现状已共用 `CarrierReadings`，`EnemySpawnBuilder.cs:146`；云端澄净敌人行装配 `fw_acid`、`fw_oilleak`、`fw_nitrogen`）。
  - **EMG3-FW-01 现状更正（2026-11-05）**：上句“同一套编译器”尚未成立——敌方组装武器只共用旧读法表（`EnemySpawnBuilder.WeaponOf` → `CarrierReadings.Build`，不编程序、不走 `LegacySkip`），同一固件在玩家侧走声明轨、在敌方侧仍按旧 `readFields` 结算；敌方接同一套编译器归 EMG4-HIJ-01（DEBT-EMG3FW01-01），完成前 EMG4-CLEAN-01 不得删旧 `readFields`。
  - **FG11-FAC-01 现状更正（2026-11-17）**：上一句已过时——EMG4-HIJ-01 起敌方组装武器经 `CombatSite.EnemyWeapon` 与玩家同一编译器编程序，EMG4-CLEAN-01 起战斗不再读 `readFields`；敌方武器以 `CombatSite.EnemyWeapon` / `EnemySpawnBuilder.WeaponOf` 现状为准。FG11-FAC-01 起 Demo 与静默带武器的非首领敌人也加了 `assembled`（DEBT-FG9FAC02-04），首领不装配（组件列是固定奖励，待用户复核）。
- 敌方单位行在 `fg.TbChannelDecl`（`ownerKind = enemy`）声明专属行为的读写端口；不得按单位 ID 写反应特例（FG10-FAC-01 卡片第 4 步补这一句）。
  - **FG13-FAC-01（2026-11-19）**：白潮 5 类单位写了敌方声明行（登陆舱写 `chs.ground` 不写 `ent.unit`：实体族要五载体行）；屏蔽塔按 FG09“通用”不写声明行，拒绝接入挂在接入判定唯一入口。白潮专属语法只看敌人表 fl* 参数列（ADR-FAC-008）。
- 反制原则（`ProjectA_GDD.md:385`）改为“针对你当前正在使用的通道交互”，反制必须预警、可读、可降低（沿用）。
- **EMG2-BOSS-01 已落地（2026-11-04）**：澄净反制按在用程序的写端口判（`ClarityCounterService.PortGroupOf`）：写 `en.heat` / `mat.fire` 算燃烧，写 `en.elec` / `en.mag` / `fld.*` 算电磁，写 `grm.*` 算引信；一枚固件只归一族（燃烧 → 电磁 → 语法取第一个），分母是在用固件枚数（不按指令数：`fw_spread` 一枚有 9 行 modify，会压过别的程序），阈值键不变。反制锁定日电抗 1，次日在场单位恢复。铸造、寂听的反制仍按固件类别，等各自的回改卡。

**FGR-EMG-161 免疫与弱点按属性 / 读端表达**
- “免疫酸”“只怕一类固件”这类设计一律写成抗性列（FGR-EMG-103）或“对某端口无读取”。FG13-END-05（FG11 FGR-END-022 阶段二）四类护盾节点是封闭枚举，弱点按端口表达如下（名称沿用旧固件家族列 `em` / `fluid` / `fuse` / `limiter`，只作命名来源，判定不看固件 ID 或家族）：
  | 护盾节点 | 只被这些端口破坏 | 玩家怎么做 |
  |---|---|---|
  | 电磁 | `en.elec`、`en.mag`、`fld.*` | 电荷注入、磁化或让场作用于节点 |
  | 流体 | `mat.*`（物质斑块覆盖节点或沾染节点） | 把物质排放到节点上 |
  | 引信 | `grm.trig` 放出的子载荷（1 代及以上）命中 | 用触发器把子弹药打到节点上 |
  | 限制器 | `en.heat`、`phs.overheat` | 持续加热到节点积热满 |
  - 节点对其余端口无读取（受伤不扣节点护盾）。第 4 步 FG11 FGR-END-022 与 FG13-END-05 卡片直接引用本表，不再“开工时定”。
  - **FG13-END-05 已落地（2026-11-19）**：内核“端口闸门”（`CombatBehaviorProfile.FlGateFamily / FlGateHp`，白潮运行状态 `CombatFleet.Gate / GateBy`，快照格式 26；敌人表列 `flGate` = em / fluid / fuse / limiter / none，按列不认 ID）。带闸门的单位挨的一切伤害都不扣耐久（`FlAbsorb` 返回 0）；电磁 = 电荷 / 磁化累积量增加（`EmgAddAcc` 出口）与敌对场覆盖（场步，每步只算一次）；流体 = 站在物质斑块里（接触节拍，`mat.*` 位）；引信 = 载荷上下文代数 ≥ 1 且程序节点由触发器展开的命中，按伤害 × `flagship.gate.hit_scale`；限制器 = 积热累积量增加与处在过热相态（每秒 `flagship.gate.phase_rate`）。削减口径 `flagship.gate.*`（fg.TbHomeTuning），削到 0 当场击毁（击杀归最后一个削减它的来源）。对照矩阵见 `FgFlagshipSelfCheck` C2。

**FGR-EMG-162 回收敌方固件**
- 沿用掉落、反破解、核心裸跑（`ProjectA_GDD.md:180-183`、`:367-369`；FG08 FGR-LOOT-001）。新增：图鉴与击杀悬停显示敌方单位的程序（读写端口），让玩家知道“这台敌机带的固件能和我的什么交互”。

**FGR-EMG-163 信号劫持（取代“感染”）**
- 写 `hij.hack` 的固件命中时给目标加入侵度（`phs.hack`）。目标在入侵度 ≥ 阈值期间阵亡 → 不留残骸，原地以 `emg.hijack.hp_ratio`（30%）耐久重启为己方，持续 `emg.hijack.seconds`（30 秒），带着它的原生程序为玩家作战，期满自毁并留下残骸。
- 拦截与结算一次（ADR-EMG-001 ⑰、第 7 节第 18 条）：在阵亡统一入口（FGR-EMG-113）发击杀类玩法事件**之前**判定可劫持；成立时不发击杀事件、改发“已劫持”玩法事件，不生成残骸、不回收墓碑。热更层把敌人记录记为“被劫持”（不算阵亡），掉落与击杀计数推迟到期满自毁（或被击毁）时只结算一次，击杀者 = 劫持者；同时把它从攻城 / 突袭队伍摘除（认领键释放、突袭剩余数按“已离队”减一）。劫持体的行为在内核里自主运行，不依赖热更层命令。
- 被劫持单位按 AI 教义行动（跟随劫持者、攻击最近敌对单位），属于 FGR-BASE-020 例外第二种；不接受编队命令，不能被接入。
- 占用劫持者的刷写带宽（= 其原生程序条数，FGR-EMG-036）；每名玩家同时 ≤ `emg.hijack.max`（2）台。
- 精英与首领：入侵抗性默认 1（不可劫持），是否开放待用户确认。
- 题材口径：玩家是信号，劫持 = 在敌机控制器里写入一段重启程序，与“玩家是信号”的设定一致；代码内部状态位 `Infected`（`Sim/SimTypes.cs:315-316`）不改名、不复用。
- **EMG4-HIJ-01 已落地（2026-11-10）**：内核 `Sim/Combat/CombatLogic.Hijack.cs`——`hij.hack`（码 1201）inject 写端在命中处经 `EmgAddAcc` 给敌对目标加入侵度；`CombatLogic.Kill` 发击杀类事件之前调 `EmgTryHijack`（入侵度 ≥ `phs.hijacked` 阈值、敌方非结构非外部血量、击杀者是存活己方单位、入侵抗性 < 1、台数 < `emg.hijack.max`），成立时不阵亡、改发玩法事件 `Hijacked`（23），不成立写 `HijackRefused`（25，上限满 / 抗性）；行为种类 `Hijacked`（16）由内核自主运行（射程内打最近敌人、感知内靠近、否则跟随劫持者，不读编队命令）；期满 / 劫持者阵亡 / 被击毁都回到 `Kill`，先还原原阵营 / 行为 / 攻城职能、发 `HijackEnded`（24），再照常 Killed（击杀者 = 劫持者）、留残骸、掉落与击杀只结算一次；劫持瞬间清攻城职能与队伍（队伍计数减一），期满时 SiegeKilled 带原队伍一次。精英与首领入侵抗性下限 `emg.hijack.elite_resist`（缺省 1，按 Elite / 外部血量 / 首领核心属性判，不按 ID）。刷写带宽：敌方组装武器总登记刷写变体表，劫持时占劫持者 min(原生条数, 剩余带宽) 条，不够时武器换成“前 k 条”变体。敌方组装武器经 `CombatSite.EnemyWeapon` 与玩家同一编译器编程序（DEBT-EMG3FW01-01 关闭），击杀悬停与图鉴显示敌方程序（读写端口）。`hij.hijacked` condition 与 N39～N41 正式固件随 EMG4-FW-01（**已落表 2026-11-10**：N40 劫持中继让被劫持的敌机改刷劫持者去核心程序、占带宽；N41 反夺控广播 0 号频道，FG-GAP-211，待用户确认；详见 FG19A 第 6 节注）。

**FGR-EMG-164 镜像复制按继承规则（FG11-FAC-01）**
- 镜像体复制玩家在其附近最近一次发动的核心固件，得到“本地版本”（`FG09:246`）。按本文：复制品是 1 代程序，容量 `C(1)`，占镜像体自身的刷写带宽；复制品不能再被复制（代际），复制触发器时其子载荷按容量截断。
- 第 4 步把这句写进 FG11-FAC-01 卡片的“必须同时交付”。
- **EMG4-HIJ-02 已落地（2026-11-10）**：编译器 `EmgProgramCompiler.CompileCopy`（根节点代号 1：根容量 C(1)，触发器子载荷从 2 代起、2 代再触发记“代际已满”；混合固件照常展开为 2 条再受容量约束；程序标志 `IsCopy`，来源本身是复制品时拒绝，原因键 `emg.mirror.refuse_copy`）；地点服务 `CombatSite.MirrorCopy`（按镜像体剩余刷写带宽从末尾截断，复制品条数经内核 `FlashSelfCopy` 计入镜像体自己的占用；换复制新固件时旧复制品先让出带宽）。镜像体单位与“最近一次核心固件”的侦测随 FG11-FAC-01（DEBT-EMG4HIJ02-02）。
- **FG11-FAC-01 已落地（2026-11-17）**：`CombatSite.Mirror.cs`——核心固件发动（玩法事件 ReactionFired 的门控发动 / 声明轨 `OnDeclCoreReaction`，与核心冷却同一时刻）时，敌人行 effectRange 内按读法 mirror 识别的镜像体复制那一枚（同一枚不重复、两次复制至少隔 `overclock.mirror.copy_cooldown` 游戏秒），截断 / 拒绝原因发通知，悬停显示复制品；复制记录随敌人记录存档，复制前武器读档后按敌人行重编（ADR-FAC-006 第 13 条）。

**FGR-EMG-165 夺控、槽位封锁、劫持共用事件与术语**
- 术语统一（第 4 步改 FG09、FG10、FG11 与卡片）：

| 术语 | 方向 | 实例 |
|---|---|---|
| 信号劫持 | 玩家 → 敌机 | 本文 FGR-EMG-163 |
| 夺控 | 敌方 → 己方机器 | 信号幽灵（FG12-EVT-03）、根权限压制（FG13-END-05） |
| 槽位封锁 | 敌方 → 玩家信号核槽位 | 余烬主机（FG11-BOSS-01，原称“槽位劫持”） |
| 反向接入 | 玩家夺回被夺控的机器 | FG12-EVT-03、FG13-END-05 |
- 三者共用事件 `evt.hijack` / `evt.seize` / `evt.release` 与一套状态机，不各写各的。
- 槽位封锁时，被封槽里的指令在重编译时视为空槽（程序树按 FGR-EMG-031 重排），封锁解除立即恢复，冷却不重置（沿用 FG11-BOSS-01 卡片语义）。
- 夺控、反向接入的覆盖判定沿用 FG01。AI 永远不用核心固件、不填接入口（FGR-SIG-090）不因劫持改变。
- **EMG4-HIJ-02 已落地（2026-11-10）**：一套状态机 = 内核同一张表（`CombatData.Hijacks`，快照段 27，同版本 20 内追加方向与状态位 / 反向接入时刻 / 来源码）+ 热更层统一入口 `SignalSeizeService`。夺控：己方非结构单位翻成敌对阵营、行为 `Hijacked`（与劫持体同一教义：攻击最近敌对单位、不读编队命令；夺控者为 0 时原地待命），玩家正接入的那台与已被控制的单位拒绝；击倒 = 瘫痪（独立状态位，内核 `Kill` 开头与热更层外部血量致死伤害两处拦截，不发 Killed / evt.death、自毁装药不起爆、不可选中，DEBT-EMG1FW02-03 关闭）；期满（缺省 `emg.seize.seconds` 45 秒，0 = 直到调用方解除）/ 反向接入（玩家对它发起接入，覆盖判定沿用 FG01，引导 `emg.seize.reclaim_seconds` 3 游戏秒）/ 来源单位阵亡 / 调用方解除 → 归还，瘫痪的恢复到 `emg.seize.recover_ratio`（30%）耐久；地点卸载按期满归还。远征 / 室内地点的右键攻击与直控瞄准认被夺控的机器（敌人 ID = `seized:` + 机器编号，只在本次命令里用、不进存档），夺控结束时己方对它的攻击命令以“目标丢失”结束；统一入口可带夺控者的敌人实例 ID（来源被击毁即归还，给了却不在本地点则拒绝）；接入过渡中的目标与已接入的同样拒绝夺控。槽位封锁：信号核存档域 `SlotBlocks`，`SignalCoreService.ActiveContentIds` 把被封槽当空槽，接入中的机器按版本号重编译、程序树按 FGR-EMG-031 重排（被封槽是触发器时下游回到上一层节点，HUD 槽位与信号核面板的原因行写明），冷却按内容 ID 记、不重置，解除立即恢复同签名。共用事件：劫持成立发 `evt.hijack`；夺控发 `evt.seize`（Code = 来源）；劫持 / 夺控结束发 `evt.release`（Code = 结束原因 × 256 + 来源）；封锁 / 解除给玩家此刻接入的机器注入 `evt.seize` / `evt.release`（Code = 来源、Other = 槽号）。劫持上限只数劫持方向。HUD 状态行列出被夺控的机器（剩余 / 瘫痪 / 反向接入进度）与被封锁的槽；悬停写“由敌方信号驱动”。具体的信号幽灵、余烬主机、根权限压制只调用 `SignalSeizeService`。术语按第 14 节 #12：槽位封锁（原称“槽位劫持”）。

### 7.6 时间节拍（通道 13，阶段 3）

**FGR-EMG-170 全局节拍**
- 内核时钟每 `emg.tempo.beat`（0.5 秒）发一次 `evt.beat`，按内核时间计，与帧率、倍速、是否被观察无关（内核固定 60 Hz 步，`CombatLogic.cs:11-19`）。

**FGR-EMG-171 周期指令与相位**
- 读 `tmp.beat` 的指令声明周期（拍数 `amount`）与相位（`param2`）；在“拍序号 % 周期 = 相位”的拍上执行。现有时钟脉冲（`fw_clock`，`RhythmModule`）改用此读法（FG19A 定）。
- 相位默认 = 指令在程序里的序号 % 周期，玩家调槽位顺序即可调相位。

**FGR-EMG-172 相位对齐（齐射）**
- 同一台机器、或同一中继组内，同一拍有 ≥ 2 条节拍指令执行时，本拍对这些机器置 `tmp.sync`；读 `tmp.sync` 的指令在本拍执行（例：对齐时把本拍各机器的触发器子载荷同时放出 = 齐射）。
- 每台机器每拍 `tmp.sync` 最多触发一次。
- EMG3-SQD-01 落地口径（2026-11-05，DEBT-EMG3TMP01-02 关闭）：中继组 = 某台活着的同阵营中继机器的中继范围内的机器；本拍执行节拍指令的机器，本机条数加上与它同组的其他机器的条数合计 ≥ 2 即置 `tmp.sync`（`CombatLogic.EmgGroupSync`，每台机器每拍仍最多一次）。计数仍在元程序条件与 chs 门控之前（DEBT-EMG3TMP01-04，同样适用于组内计数）。验收 `FgEmgSquadSelfCheck` G。
- EMG3-FW-02 落地口径（2026-11-06，DEBT-EMG3TMP01-04 关闭）：计入对齐的节拍指令只算本拍真的执行的——被元程序条件 / 随机关掉、被延后的、读 `chs.*` condition 而出手者此刻不满足的都不计（`CombatLogic.EmgBeatExecNow`，与出拍结算同一函数）。相位对齐拍上放出的子载荷第 k 份朝放出点第 k 近的敌人（N42 齐射同步“向 2 个最近敌人各放 1 份”，按推荐默认执行，待用户确认）。验收 `FgEmgTempoSelfCheck` D、`FgEmgStage3FirmwareSelfCheck` E。

---

## 8. 可读性

**FGR-EMG-180 因果链记录（对接 FGR-BASE-020）**
- 每次出手、每次世界源排放分配一个因果链 ID；其后代事件、载荷、斑块、实体、规则结算都继承它（FGR-EMG-061）。合并的斑块记“合并自链 X、Y”。
- 内核每地点保留最近 `emg.chain.ring`（256）条链记录（环形缓冲，只含值类型）：链 ID、父链、节点种类（出手 / 触发 / 规则 / 相变 / 转发）、端口或规则 `StableKey`、源单位、位置、时刻、链深。
- 热更层只在玩家打开面板或悬停时读取（O(环长)），不按帧读。链记录不进存档（与“反应日志不存档”一致，`FG02:258`）；可靠计数照常进存档（FGR-EMG-067）。
- 阶段 1 落地口径（EMG1-CHAIN-01，2026-10-29）：可靠计数在快照格式 16 的 Emg 段新开段 15（规则计数槽：槽下标 + 稳定键 + 次数，槽位本场不挪）与段 16（按事件码的入队计数），按 ADR ⑩ 自描述段约定不升 `FormatVersion`；实体种类计数取各实体稳定 ID 的发号器（已在快照里）。`evt.react` 的 `Code` = 计数槽下标（ushort 放不下 32 位稳定键，稳定键经槽下标取）、`Other` = 目标单位、`Value` = 累计次数。产物上的持久 `Owners` 字段随 EMG2-MAT-01 斑块落地；阶段 1 的归属（4 个规则）由环记录派生（DEBT-EMG1CHAIN01-02）。“只跳已标记”的计数口径：连锁指令带“已标记”偏好且这一跳确实落在已标记目标上即计（`[电弧, 标记跳转]` 合并后先跳已标记的那一跳同样计）。
- 因果链里的每个自动动作都能显示来源：“由 A 车（漏油）留下 → 由 B 车（燃迹）点燃 → 规则：爆燃 → 燃烧区”；中继转发显示“由中继转发”；教义动作显示“由教义触发”。

**FGR-EMG-181 战斗中查看**
- 悬停斑块、残骸、单位相态图标：显示“这是什么、谁造成的、接下来会怎样”（例：“油 · 来自 A 车 · 遇明火会整片燃烧”）。
- “因果链”键（可重绑；临时默认键 `T`，登记进战略与接入两个输入上下文，开工先与 `InputBindingSet` 做冲突检查，冲突时改取 FG13 第 5 节默认快捷键表未占用的键；正式默认键位由 FG15-UX-01 定，DEBT-EMG1CHAIN01-01）：在光标附近叠加显示最近 N 条链的连线与文字；战略暂停中可用（B09）。EMG1-CHAIN-01 冲突检查结果（2026-10-29）：`T` 在战略上下文已是“命令：攻击”（FG0-UX-01 并入的旧动作），临时默认键改为未占用的 `Ctrl+T`；N = `emg.chain.overlay_chains`（4，叠加最多 8 行）。
- 首次触发某条交互时沿用 FGR-FW-043 的慢放、镜头轻推与弹名字（慢放只在镜头正看着该地点时发生，三个开关在暂停菜单“战斗反馈”）。
- 大量结算时聚合显示（“爆燃 ×12”），每秒弹字上限沿用 6 条。统一用字“爆燃”，GDD 与 FG02 里的“燃爆”在第 4 步改为“爆燃”。

**FGR-EMG-182 伤害归因改为交互链口径**
- 取代 `FG02:197` 的“反应额外伤害”：交互伤害 = 由规则产物（斑块、破片、子载荷以外的规则生成物、相变效果）造成的伤害；按因果链归给链上各台机器（平分），按规则 `StableKey` 统计。（按推荐默认执行（2026-11-12），待用户确认（2026-11-16 开 M11 手续补记）：不做逐机完全守恒的集合池，同一产物归属先由 4 格扩到 8 格（FG11-ATTR-01 ⑤），超过 8 台按 DEBT-EMG2DISC01-06（LANDING-PLAN 第 12 节 #25））
- 统计面板与离家报告显示：各交互次数、交互伤害占比、最长链深、本场新发现数（B19）。
- 阶段 2 落地口径（EMG2-DISC-01，2026-11-04）：规则产物的伤害在内核统一扣血入口记账——斑块接触、斑块沾染的持续伤害、规则附带伤害、破片、相态持续伤害；打敌方进 `EmgAttrRows`（按“规则键 + 归属”合并，不进快照），热更层每步读一次写进场次（`CampaignFgStateDomains.cs` `ReactionSessionRecord` 新增字段，缺省 0）。斑块追加 `RuleKey`（段尾只追加，格式仍 17）；排放的物质与相态持续伤害没有规则键，只进交互伤害总量。归属 = 产物的 `Owners`，平分给其中登记为机器的单位（敌方、炮塔不分）。环不进快照，所以进快照的 `Owners` 只用持久数据：单位层规则的产物斑块取沾染来源 + 这一次带来沾染的斑块 + 点火方，链上单位只进本步伤害行。没有图鉴名字的通道规则按 `rule:<稳定键>` 记行（含次数），显示规则说明。突袭结算面板与离家报告的突袭段按场次号读同一组交互数字。
- 补全口径（FG11-ATTR-01，2026-11-18；只改统计与悬停，不改血量、胜负与任何玩法结果）：① 斑块沾染的持续伤害按“（单位, 状态位）最后由哪块斑块挂上”记归因（稀疏沾染来源表，快照段 37），StepStatus 每拍扣血时按这一位占持续伤害的比例计入——离开斑块后残留的秒数照算、几块斑块沾同一位只记一次、别的来源再挂同一位后不再算交互；② 单位层沾染反应（A 车点着沾了 B 车油的敌人）归属 = 沾染来源（状态位来源单位 × 32 位，快照段 36）+ 这一次的斑块 + 链上单位 + 点火方，B 也分到；③ 相态持续伤害归这个相态自己的来源（每单位每相态一份，快照段 36；A 点着后 B 冻过一下，燃烧伤害仍归 A）；④ 破片与单位层反应的规则键 / 归属先扫环，环里没有（被覆盖或刚读档）、或环里只剩这条链的后段而规则节点已被挤掉时，查持久“链号 → 最近规则键 + 归属”表（512 格直映射，快照段 38；表在前、环在后合并归属），破片在环外仍带规则键；⑤ 同一产物归属 8 格（满格先挤在场的敌方 / 炮塔 / 结构，再挤最早的己方；超过 8 台机器见 DEBT-EMG2DISC01-06）。内核快照格式 23（三段只在非空时写，旧档缺省 = 来源不明）。悬停单位在累积阶段也显示来源，来源不明写“来源不明（环境 / 斑块）”（FGR-EMG-181）。

**FGR-EMG-183 组合图鉴条目**
- 每条具名交互规则一个条目：两侧端口、主结果、首次发现时的因果链快照（哪台机器、哪些固件 / 部件、在哪个地点）、已触发次数。未发现显示剪影与“由哪两类通道产生”的提示（不给配方）。
- 另设“语法”条目：第一次组成 1 代、2 代子弹药，第一次用到每种元程序，第一次触发每种事件。
- 图鉴跨存档共享沿用 D-17（`ProjectA_GDD.md:508`）；只记录发现，不提供数值加成（第 4 步给 `ProjectA_GDD.md:79` 补半句）。
- 成就（FG15:156）改为“组合图鉴发现 N 种交互”，阈值由 FG15-SYS-04 定（2026-11-23 定为 N = 20：具名交互规则 28 条、图鉴 Reaction 条目 29 条的约 70%，进度读图鉴、以图鉴条目为准；图鉴跨存档共享，沙盒同样计入；自检断言 N ≤ 条目数）。
- 界面编号：组合图鉴 = FGU-49（FG13 界面编号表，从图鉴与资料库 FGU-38 进入）。

**FGR-EMG-184 友伤与自伤提示**
- 己方单位被己方留下的物质、能量、破片伤害时，按警告级通知聚合（“B 车被 A 车的带电水洼电击 ×3”），可定位到位置（B08）；因果链里标“友伤”。
- 阶段 2 落地口径（EMG2-DISC-01，2026-11-04）：内核按“受伤者 + 留下者 + 来源”一步合并一条；同一组合每 `emg.friendly.notify_seconds`（1 游戏秒）最多发一条（持续接触不刷屏），聚合数字是通知中心的“友伤（N 次）”；归属里只有敌方或没有归属（世界源）时不算友伤。通知文本写来源（物质名 / 电弧 / 反应 / 破片）。

---

## 9. 获取驱动

**FGR-EMG-190 首次发现即开放**
- 取代“按阵营批次开放命名”（`FG02:180-188`）：任何具名交互第一次结算即报名字、进图鉴、播首次反馈。现有 `NamedReactionCatalog.OpenBatch`（`:114`）与云端 `ReactionBatchService`（origin，FG10-REACT-01）在阶段 2 改为“首次发现记录”，开放通知文本键 `reaction_batch` 改为“新发现”通知。
- 首次记录沿用存档字段 `CampaignState.ReactionFirstTriggers`（按 `StableKey`），并在旁边新增语法发现记录字段（新增字段缺省为空，不升 schema，FGR-EMG-212）。
- “新发现”通知为信息级，同类聚合（B08）；同时发引导钩子事件 `emg_first_discovery`（内容归 FG15-UX-04）。
- 阶段 2 落地口径（EMG2-DISC-01，2026-11-04）：`OpenBatch` 与 `ReactionBatchService` 已删除，改为 `ReactionDiscoveryService` + `ReactionFeedback.RecordFirst`；通知类型 ID 仍是 `reaction_batch`（不改内容 ID，FGR-EMG-210），文本改“新发现”。语法发现记在 `CampaignState.GrammarDiscoveries`（`gen.<代>`、`evt.<事件码>`；元程序条目随阶段 3，DEBT-EMG2DISC01-03）。旧档：`OpenReactionBatches` 保留只读，不伪造 `ReactionFirstTriggers`；其中的批次当时已通知过名字，这些反应第一次结算照常写记录与首次反馈，只不再弹“新发现”。`fg.TbReaction` 的 `batch` 列保留，只给这个判断用。

**FGR-EMG-191 三选一显示“与现有固件可产生 N 种新交互”**
- 待分拣数据包（`ProjectA_GDD.md:367`）里的每个候选（固件或部件）显示：“与你现有的固件 / 部件可产生 N 种新交互（已发现 M 种）”，悬停展开列出交互名（未发现的显示两侧端口类别，不显示名称）。
- 计算：N = 规则表中尚未发现、一侧端口是候选的写端或读端、另一侧端口能由玩家“拥有”的内容提供的规则数。“拥有” = 仓库、信号核、蓝图里可用（已破解或可直接用）的固件，库存部件，已解锁底盘的特性，以及世界常驻源（地点危害带、泄漏流体）。语法类新增（候选带来玩家没有的触发事件种类或元程序）另显示“新语法：定时触发”等标签，不计入 N。
- 只给信息：三个候选同样展示，不排序、不高亮、不推荐（不做智能延续）。
- 在打开数据包时计算一次（热更层，O(候选 × 端口 × 规则)，≤ 1 毫秒），不按帧。

**FGR-EMG-192 部件也是通道源**
- 作战组件、功能组件、结构模块、底盘特性都在 `fg.TbChannelDecl` 声明读写端口（FG19A）。例：斥力震波炮（原推铲）写 `fld.push`（对残骸同样生效）、电晕场写 `fld.corona`、折叠信号中继提供 `sqd.relay`、过载液冷排（原散热鳍）读 `en.heat`。
- 每个阵营带来新的端口源（新物质、新事件读法、新部件），取代“每阵营 ≥2 条新反应”（`FG02:188`、`ProjectA_GDD.md:237`）。
- **FG11-REACT-01 核对（2026-11-17）**：超频阵营带来的端口源——敌人行声明（冲刺 / 蓄热 / 光环 = 写自身热；过热泄爆 = 读阵亡 / 完整度、写 `en.heat`），泄爆按声明幅度往半径内单位积热、斑块升温（此前只扣伤害；幅度 60 热量单位为临时值，按推荐默认执行，待用户确认，FG15-BAL-01 重定）；标志组件两件（蓄热连射枪、全开散热鳍冠）。四条超频计划反应在超频内容下：电解靠玩家电 / 酸与世界酸沼（超频不新增配料，FG19B §4.1）、玻化可由泄爆或玩家热源触发、回路溶断 / 连锁锈蚀读残骸（超频单位阵亡即可），均有“只有一种配料不发生”的对照（FgOverclockReactionSelfCheck）。

**FGR-EMG-193 实体部件重复获得 = 多一台车能装**
- 作战组件、功能组件、结构模块、底盘部件是装备库存：重复获得只增加库存数量，每台机器装配消耗一件；不做 Mk 等级、不做同名堆叠、不因重复获得改任何数值。
- 同一台机器同名部件最多装 1 件（例：重甲不能侧挂、前挂各一件）；蓝图校验拒绝第二件并给原因文本 `emg.compile.part_duplicate`（“同名部件每台机器限装 1 件”）。
- 同一台机器上不同部件写同一 `prop.*` 端口的 `modify`（例：货舱 `prop.mass` +20%、重甲 `prop.mass` +50%）按（端口, 角色）合并为相加，合计上限 `emg.part.prop_sum_cap`（+100%）；超出部分无效并在装配预览显示。
- 仓库满时可拆解为技术数据（沿用“没选中的转技术数据”口径，`ProjectA_GDD.md:367`）。FG08 目前没有重复件规则（底稿 06 §2.5），第 4 步补进 FG08 FGR-LOOT-020。
- 固件芯片本来就是可多份的物品（`FG02:213-216`），不受本条影响；同一程序节点里重复的固件按 FGR-EMG-017 无效。

**FGR-EMG-194 超模组合记入图鉴当奖励**
- 一次根出手的因果链达到链深 3，或一次根出手结算 ≥ `emg.codex.extreme_count`（12）次交互时，在对应图鉴条目上记“极限”标记，首次给一次技术数据奖励 `emg.codex.extreme_reward`（20）。不封堵、不削弱该组合；是否需要调整由 FG15-BAL-01 依据模糊测试器数据决定。

---

## 10. 护栏

### 10.1 性能

**FGR-EMG-200 帧率口径（120 帧，待用户确认）**
- 用户口径：开发标准最低 120 帧（8.33 毫秒 / 帧）。FG15 FGR-SYS-042（`FG15:106-110`）仍写“推荐配置 60 帧：热更层 ≤ 4 毫秒、内核（物流 + 战斗）≤ 6 毫秒”。两者冲突，**待用户确认是否把 FG15 改为 120 帧**；本文一律按 120 帧做预算。
- 口径：**全部已载入地点之和**。每个世界步推进全部已载入地点的内核（家园、裂城、铸造前哨、各室内场地各跑一次 `SimStep`，与镜头无关，ADR-EMG-001 事实 1.20），家园长期留存的斑块与残骸会和远征地点的满载战斗同帧运行；下列“内核”一律指一个世界步里所有地点内核耗时之和，上限不得按“是否被观察”区分（FGR-BASE-021）。逐地点分摊与世界级总上限（`emg.patch.world_capacity`、`emg.bus.world_per_step`，FGR-EMG-202、第 18 节）见 ADR-EMG-001 ⑬。
- 本文预算（建议值，ADR-EMG-001 用性能场景实测后定稿）：
  - 涌现新增的内核开销（程序树、事件总线、斑块、传导、相变、残骸、场对实体）在“涌现满载场景”（FGR-EMG-203）下 ≤ 1.0 毫秒 / 世界步（p99，全部地点之和）；
  - 战斗内核（全部地点之和）：1x（最坏 1 步 / 帧）≤ 3.0 毫秒 / 帧；3x（最坏 2 步 / 帧）每世界步 ≤ 1.5 毫秒，即 ≤ 3.0 毫秒 / 帧（p99，ADR-EMG-001 第 7 节第 5 条），保证内核步落在的那一帧仍在 8.33 毫秒内；3x 是否同守 120 帧待用户确认（按推荐默认执行（2026-10-28），待用户确认：3x 也守 120 帧、每世界步 ≤ 1.5 毫秒，热更层整体预算 2.0 毫秒 / 帧（其中涌现相关仍 ≤ 0.1 毫秒，见下）；EMG1-BUS-01 的 `FgEmgBusSelfCheck` J 段按此判单步耗时）；
  - 内核合计（物流 + 战斗）≤ 4.3 毫秒 / 帧（战斗 3.0 + 物流 1.3，ADR-EMG-001 ⑬）；
  - 热更层涌现相关开销 ≤ 0.1 毫秒 / 帧，且与敌人、弹体、斑块数量无关；
  - 每帧托管堆分配接近 0（沿用 FGR-SYS-042）。
- 内核现为单线程 Burst `IJob`（`Sim/Combat/CombatKernel.cs:1186-1187`）；斑块节拍与传导是否拆成并行作业由 ADR-EMG-001 决定，前提是结果与线程数无关。

**FGR-EMG-201 复杂度红线**
- 逐单位、逐弹体、逐斑块、逐残骸的 O(N) 逻辑只能在 `Sim/`（Burst）。
- 热更层只做：装配变化时编译程序（O(程序长度)）；每步读脏列表（O(本步变化的规则数)）；按需读因果链环（玩家操作时）；打开数据包时算 N（FGR-EMG-191）；处理地面标记与劫持等玩法事件（受 64 / 步）。
- 斑块邻接、斑块 × 单位、场 × 弹体一律经空间哈希，不做全表两两扫描。

**FGR-EMG-202 容量表（每地点）**

| 项 | 上限 | 满了怎么办 |
|---|---|---|
| 弹体池（含子弹药、破片） | 4096（现有，`CombatTypes.cs:1099`） | 生成请求顺延（FGR-EMG-063） |
| 物质斑块 | `emg.patch.capacity` 1024 | 合并 → 最早同层提前到期（FGR-EMG-082） |
| 长期留存固态斑块（家园 / 前哨） | `emg.persist.patch_max` 128 | 最早的崩解为碎屑 |
| 残骸 | `emg.wreck.capacity` 256 | 最早的崩解为碎屑斑块 |
| 活跃场 | `emg.field.capacity` 64 | 新场不生效，预览与调试层可见 |
| 无人机 | 512（现有）；每机 8（现有） | 沿用 |
| 交互规则 | `emg.rule.capacity` 256 | 表校验拒绝超量 |
| 事件 / 步 | `emg.bus.per_step` 512 | 顺延不丢 |
| 事件队列 | `emg.bus.capacity` 16384 | 同类合并计数；模糊测试器报警 |
| 链深 | 3 | 截止并计数 |
| 子载荷代 | 2 | 编译期“代际已满” |
| 一次根出手的载荷总数（同一链同时存活） | `emg.tree.max_payloads` 16 | 生成请求排队顺延 |
| 劫持单位 | 每名玩家 2 | 新劫持不生效并提示 |
| 地面标记 / 冻结桥 / 熔坑 | 64 / 8 / 8 | 合并相邻 / 不生效并提示 |
- FG15 规模预算“同时存在的弹体 1,500”（`FG15:101`）是同屏预算，弹体池 4096 是容量，两者不冲突。
- 世界级总上限（ADR-EMG-001 ⑬，阶段 2 多地点满载实测定稿）：全世界斑块 `emg.patch.world_capacity`（2048）、每世界步总线处理总条数 `emg.bus.world_per_step`（768）。热更层只在地点载入 / 卸载时按已载入地点数重分各地点的 `emg.patch.capacity` 与 `emg.bus.per_step`（O(地点数)，不按帧、与观察无关；分摊表与扣减顺序见 ADR ⑬），上表“每地点”列是单地点最大值；各地点单步额度未用完不转让（保持确定性）。

**FGR-EMG-203 涌现满载性能场景**
- 在 FGR-SYS-043 固定性能存档之外，新增“涌现满载”场景，**必须是多地点场景**（FGR-EMG-200 口径）：远征地点满载战斗（敌人 200、己方机器 120、炮塔 80、同屏弹体 1500、斑块 1024、残骸 256、活跃场 64、无人机 512、事件持续 512 / 步）+ 家园（后期家园、长期留存斑块 128 + 残骸 256、最大规模突袭的防线战斗）+ 1 个前哨常态负载，同一世界步推进；测量沿用 ADR-ARC-003 的环境与换算（`CombatBench` 200 突袭者 + 80 炮塔场景上加负载，ADR-EMG-001 ⑫）。
- 每个 FG-EMG 阶段出口与此后每个里程碑出口各跑一次；FG15-SYS-02 汇总。判定：
  1. 阶段 1：① FGR-SYS-043 旧固定性能场景（程序表为空）对 M10 收尾基线退化 ≤ 10%；② 涌现满载场景在阶段 1 首次建立，只判 FGR-EMG-200 的绝对预算，其结果作为后续阶段的“上一次”。
  2. 阶段 2 起：两个场景都判绝对预算，并与上一次相比退化 > 10% 视为未通过（沿用 FGR-SYS-043）；本阶段新增的满载项（斑块、场等）按“预期差异”标注，不算退化。（按推荐默认执行（2026-11-16），待用户确认：本条的“未通过”（对上次退化 > 10%）与第 3 条的超 2 倍线一律不阻塞阶段或里程碑出口、功能照常交付，也不得据此砍功能、用近似代替或下调满载规格：超 10% 记性能警告并写来源，超 20%、到 2 倍或比上一张卡涨 50% 的登记 DEBT 交 FG15-SYS-02（`.claude/rules/projecta-fullgame.md` 第 7 条；LANDING-PLAN 6.3 节性能口径、第 12 节 #21）。FG-M11 起的对比基线 = EMG-R 收尾最终代码实测（M10-BASELINE 性能节））
  3. EMG4-FUZZ-01 “加满”场景（上列全部满载项同时加满：斑块 1024、无人机 512、事件持续 512 / 步、同屏弹体 1500）：只按 1x 战斗内核每帧 3.0 毫秒判（p99，推荐配置换算），超线不到 2 倍记性能警告、不判失败，3x 倍速下允许掉帧；不做内核并行化、不下调满载规格。常规涌现满载场景照旧按上面的 3x 口径判。实测 Editor batchmode 推荐配置超 1x 预算但不到 2 倍（各轮实测 1.4～1.6 倍，最终数字以 EMG4-FUZZ-01 证据与 `production/qa/perf-baseline/EMG-FULLLOAD-MAX.json` 为准；DEBT-EMG4FUZZ01-01，ADR-EMG-005）。实测斑块最少约 996 块（理论上限 1024 = 各物质软上限之和 + 世界源，软上限决定，断言下限 960）。按推荐默认执行（2026-11-11），待用户确认；FG15-SYS-02 真机复测仍超时另开内核并行化卡（ADR-EMG-001 ⑬ 候选：斑块节拍与传导并行，结果与线程数无关）。

### 10.2 存档兼容

**FGR-EMG-210 不改任何内容 ID**
- 见 2.8 节。固件 ID、旧基因 ID、标签 ID 与位号、反应 ID 与 `StableKey`、Luban `cell/` 命名空间全部不改。因为不删 ID，`SaveContentReconciler` 与 `fg.TbRemovedContent` 不受影响（`GL/Campaign/SaveContentReconciler.cs:32-`）。

**FGR-EMG-211 内核快照升级**
- 每个给内核加状态的阶段，升 `CombatConst.FormatVersion` 一次（本机 14、云端已 15，`Sim/Combat/CombatTypes.cs`）：阶段 1（程序表、弹体代号 / 节点 / 沾染 / 剩余穿透与反弹、事件队列、残骸、破片）；阶段 2（斑块、累积量、场）；阶段 3 / 4 按需。
- 读取旧版本时补默认值：旧弹体按 0 代根节点、无沾染；旧“像物质的区域”按 FGR-EMG-087 映射为对应斑块；无法映射的保留为旧区域直到到期。
- **EMG2-MAT-01 已落地（2026-11-01）**：`CombatConst.FormatVersion` = 17，一次铺好阶段 2 内核状态段——段 17 斑块、段 18 活跃场（EMG2-FLD-01 填）、段 19 实体档案稳定键（读档按键挪档案下标，偿还 DEBT-EMG1ENT01-07），单位段尾部追加温度 / 7 个累积量 / 相态掩码与计时 / 6 项抗性覆盖，标量段追加斑块可靠计数；规则计数 256 沿用阶段 1 已铺的段。读 ≤ 16 版快照：没有斑块、单位阶段 2 状态为 0；旧“像物质的区域”照旧是区域直到到期，转斑块归 EMG2-MAT-02（DEBT-EMG2MAT01-04）。
- `emg.stage` 缺省提到 2（EMG2-MAT-01，按推荐默认执行（2026-11-01），待用户确认）：阶段 2 端口按承接卡逐张接通，stageGate 2 的 owner 只要有一条声明用到还没有执行者的端口（`fld.*`、`ent.wreck`、`evt.react` 读端、`en.*`、`prop.heat`、物质端口的 modify），整条继续走旧读法（按端口判，不按内容 ID，`EmgCatalog.PendingPorts`）；接通一张删一项。当前只有入场引信（`evt.enter` → `grm.trig`）切到声明轨。
- EMG2-MAT-01 模糊测试固定集（阶段 2 开启后重抽）发现并当卡修的 4 处（按推荐默认执行（2026-11-02），待用户确认）：①根节点读 `evt.enter` / `evt.leave` 的程序也算“需要飞行”（ADR ③ 列表扩展；入场引信装在即时连射器上原来永远不触发）；②修复出口（没有攻击出口、主组件声明 `prop.integrity` modify）上读 `evt.bounce` 的固件整条按“本载体不适用”编译并在预览写原因（修复弹体不反弹，FG-GAP-178 ④）；③快照斑块段按斑块 Id 升序写（同一状态同一字节，读档续跑哈希一致）；④弹体记号 `EmgProjFlags` 扩到 16 位（格式 17，高 8 位作段尾追加字段），新增入口位 `NoNamed`：驻守 / 炮塔自动出手实体化的弹体命中不发具名反应（与原即时命中入口一致，偿还 DEBT-EMG1TRIG01-05）；弹体结构 120 字节（ADR ⑬ 估算 +52 → 实际 +56，满池 224 KB）。
- **EMG3-CHS-01 已落地（2026-11-05）**：`CombatConst.FormatVersion` = 18，一次铺好阶段 3 内核状态段——段 22 底盘特性运行态（拖带里程 / 源斑块、拖挂停留计时与随车斑块、冲刺计时，按单位 ID 升序写）、段 23 元程序运行态（循环计数、延后队列；本卡只铺结构，执行者归元程序卡）、段 24 节拍计数；单位段尾部追加特性机制 `Trait`（对齐空位，不增大记录）、无人机段尾部追加电荷（哨戒桩作导体，DEBT-EMG2REACT02-04）。读 ≤ 17 版快照：特性 0、运行态 / 元程序表空、节拍 0、无人机电荷 0。随车斑块装在车上、不在斑块表里，存读档天然不复制。
- `emg.stage` 缺省提到 3（EMG3-CHS-01）：阶段 3 端口按承接卡逐张接通，`chs.*` 由本卡接通；`evt.beat` / `evt.ping` / `tmp.*` / `sqd.*` / `meta.*` / `grm.anchor` 仍列在 `EmgCatalog.PendingPorts`，用到它们的 stageGate 3 owner（fw_clock、fw_resonance、struct_relay）整条继续走旧读法。
- **EMG3-TMP-01 已落地（2026-11-05）**：不升格式（仍 18）。`evt.beat` / `tmp.*` 由内核节拍执行者接通（`CombatLogic.Tempo.cs`），从 `EmgCatalog.PendingPorts` 删除，fw_clock / fw_resonance 整条切到声明轨。拍序号 = ⌊模拟时间 ÷ `emg.tempo.beat`⌋，只在地点有程序读 `evt.beat` 时推进（段 24，读 ≤ 17 版快照下一步直接接到当前拍、不补发；没有监听者时 StateHash 逐字不变）。宿主 = 在飞弹体、带程序的区域、无人机，以及格斗 / 力场 / 即时射弹在结算点留的 2 秒节拍锚点（段 23 运行态 Mode = RunBeat；EMGR-TRIG-01 起每次出手 / 每枚子弹药 / 每个小场脉冲各留一个，谐振位从普通锚点拆出、单独留按宿主合并到最近一次命中 / 结算点的谐振点，同时存活上限 4096、满了拒绝并计数，DEBT-EMGRTRIG01-01）。相位由编译器落进 tmp.beat 行 param2（声明 param2 > 0 为显式相位，0 = 程序序号 % 周期）；`tmp.sync` 按“同一台机器本拍执行的不同节拍指令序号 ≥ 2”判、每台机器每拍最多用一次，作 condition 时门控（FG-GAP-199：与 FG19A 谐振行“每拍余振”不一致，待用户复核）；跨中继组对齐归 EMG3-SQD-01（DEBT-EMG3TMP01-02）。
- **EMG4-HIJ-01 已落地（2026-11-10）**：`CombatConst.FormatVersion` = 20（ADR ⑩ 表里阶段 4 原记“19”，因 EMG3-FUSE-01 已占用 19，阶段 4 顺延为 20），一次铺好阶段 4 内核状态段——段 27 信号劫持（单位 / 劫持者 / 到期时刻 / 原阵营 / 原行为 / 原攻城职能与队伍 / 占用刷写条数 / 原武器）；熔坑（EMG4-TER-01）在同版本 20 内另开自描述段追加；冻结桥依赖的水面未落地，挂 FG18-SEA-01（DEBT-EMG4TER01-01），届时同样追加新段，不留空占位。读 ≤ 19 版快照：没有劫持。`emg.stage` 缺省提到 4（`EmgCatalog.ImplementedStage` = 4）。
- 武器表与程序表读档后由 `MachineLoadoutRegistry.Changed` 重算（现机制），快照里在飞的弹体按快照结构读完。

**FGR-EMG-212 战役存档：新增字段缺省为空，不升 schema（采用 ADR-EMG-001 ⑩）**
- 存档结构二选一（ADR-EMG-001 第 7 节第 4 条，原记 T2）本文定为 ADR ⑩ 口径：战役级新存档域（阶段 2：语法发现记录；家园 / 前哨长期留存物只在 ADR T1 核实地点内核会被重建时才走这里，否则随地点快照，FGR-EMG-150；阶段 4：地面标记新取值）一律按 `CampaignRecords` 现有“新增字段缺省为空、不升存档版本”的惯例追加（`GL/Campaign/CampaignRecords.cs:223-261` 注释），`CampaignSaveService.CurrentSchemaVersion` 保持 2（`GL/Campaign/CampaignSaveService.cs:218`）。这是技术决定，第 4 步总控复核即可，不需问用户。
- `ReactionFirstTriggers` 保留（键 = `StableKey`，语义不变），旁边新增语法发现记录字段，缺省空数组；不做“改名迁移”。
- 只有当某个已有字段的语义改变时才把 schema 从 2 升到 3，并在 `CampaignSaveMigrations` 的 `Production` 链登记第一个真实升级器（`GL/Campaign/CampaignSaveMigrations.cs:165-176`，目前为空）；按本文做法阶段 1～4 预计都不需要。
- 蓝图记录不加字段（FGR-EMG-030），只升 `ContentVersionAtCompile`，旧蓝图提示“基于已变化内容编译，请重新编译”（现机制）。
- 必须有存读档往返测试与“v2 旧档读入、新字段取缺省且行为正确”测试（FGT-EMG-040、041）。

**FGR-EMG-213 确定性**
- 元程序随机、寻的 / 侧偏、破片方向全部用内核无状态哈希（如 `math.hash(new uint4(chain, seq, salt, siteSeed))`），不维护随机数状态、与求值顺序无关、不进快照；斑块合并等查询顺序按下标比较规则决定（ADR-EMG-001 ⑬“确定性”、第 7 节第 14 条）。合并后已核实内核里没有随机数流（ADR T10 已定，EMG1-KRN-01）：内核随机统一用 `EmgRng`。同输入同种子得到同 `StateHash`，与线程数、帧率、倍速、是否被观察无关（沿用 `FgReadingMatrixSelfCheck` G、H 段口径）。

### 10.3 组合模糊测试器

**FGR-EMG-220 入口与用例生成**
- 新自检 `FgEmergenceFuzzSelfCheck`，挂在 `CellFrameworkValidate.RunAll` 分段机制上，也能单段运行（`bash tools/unity-validate.sh FgEmergenceFuzzSelfCheck`）；参数：种子、用例数、每例游戏秒数。走与正式结算同一套编译与内核（IC-REQ-010），无画面。
- 每个用例随机组装：
  - 程序：0～4 条指令，从全部可获得固件（含混合固件）中抽取，随机顺序，随机有无接入；
  - 载体：13 个主作战组件之一，可选 1 个功能组件；
  - 底盘：全部 8+1 通用车体（按 `fg.TbChassis` 全量纳入）；
  - 地形 / 地点模板：家园、破碎都市、铸造前哨、酸沼（云端落地后）、水面（落地后）；
  - 敌人：按阵营抽 3～12 个；阶段 3 起另有 2～3 台己方机器协同用例（含中继）。
- 每例默认跑 8 游戏秒、1 倍速。
  - EMG1-FUZZ-01 落地口径：“先造条件”的例外——读 `evt.cooled` / `evt.bounce` 的用例跑 14 秒、召唤载体读 `evt.expire` 的用例 4 秒后停火并跑 19 秒（无人机每次母机开火都续命，停火后才到期）；读 `evt.timer` 的飞行程序主目标放到定时到点之后才够得着的距离。确定性除同种子重跑外，抽样用例另以“每帧读全部视图 + 暂停帧 / 3x 最坏每帧 2 步”的帧步序重跑比 `StateHash`（FGT-EMG-042）；“不同线程数”维度当前不适用——内核每步 `job.Run()` 在调用线程同步执行，线程数不影响结果，阶段 4 引入并行作业后再测。零反应的“激活”阶段 1 口径：事件触发行按“被唤起”、子节点按“生成了”做行为判定，其余行（无条件修饰、效果写端、条件 / 感知读端）按“所在节点执行一次”计，条件从不成立或效果被载体忽略判不出（单固件 × 载体行为差异由零死对覆盖），按行为计数承接 EMG2-RULE-01（DEBT-EMG1FUZZ01-02）。卡死判定主跑与负向共用 `StallOf`；有源审计另有出口模式（`AuditSources(..., exitMode: true)`：stage ≤ 当前阶段仍无人引用的端口判失败），由各阶段出口旅程调用。涌现满载场景的事件负载 = 机器自然出手 + 两步之间按宿主模板经内核注入口补足（远征常态 150 / 步、每秒一次峰值 512，家园 25 / 步，分派走真实总线），“涌现新增”按两次独立运行的平均之差判。帧耗预算按 3x 倍速也守 120 帧（每世界步 ≤ 1.5 ms）——按推荐默认执行（2026-10-28），待用户确认。

**FGR-EMG-221 检查项**

| 类 | 判定 | 结果 |
|---|---|---|
| 崩溃 | 任何异常；位置 / 速度出现 NaN 或无穷 | 失败 |
| 卡死 | 单步 > 100 毫秒；事件队列连续 2 秒只增不减；时间不前进 | 失败 |
| 帧耗 | 满载用例内核步 p99 超 FGR-EMG-200 预算 | 失败 |
| 零反应 | 用例里某条指令全程激活次数 = 0（死指令）；任一读端口无源；任一规则在固定用例集中从未触发 | 失败（登记缺口） |
| 平庸 | 整个用例除基础伤害外没有任何交互 | 只报告，不失败 |
| 确定性 | 同种子重跑 `StateHash` 不同 | 失败 |
| 存读档 | 用例中途存档再读，终局 `StateHash` 不同 | 失败 |
| 积压 | 事件队列超过容量的 50% | 失败 |
| 容量 | 命中任一容量上限 | 只报告（计数与位置） |
| 数值溢出 | 单次伤害、热量、份量超出表定上限 | 失败 |

**FGR-EMG-222 新颖度**
- 每个用例记录交互键集合（规则 `StableKey`、语法条目、链深分布）。新颖度 = 本例中语料库里没出现过的交互键数 + 链深 3 次数加权。
- 报告写本地证据目录 `production/qa/evidence/`（整夹不入库）：新颖度最高的 20 个组合、死指令清单、帧耗最高的 20 个用例、各规则触发次数分布。只给策划参考，不自动改表。

**FGR-EMG-223 分阶段与常驻**
- 阶段 1：雏形——固件 × 载体 × 程序顺序，覆盖语法、事件总线、残骸。
- 阶段 2：加物质、相变、场、地点模板。
- 阶段 3：加底盘、跨机协同、元程序、节拍。
- 阶段 4：常驻——每个 FG-EMG Story 与此后每个里程碑出口跑固定用例集 500 例（≤ 10 分钟）+ 随机批；死指令数必须为 0，退化对比上一次结果。

---

## 11. 生物残留与表皮更正（提案 D）

**FGR-EMG-230 处理表**
- 层级：1 = 文案 / 文本键 / 表的显示名；2 = 外观、特效、视觉 ID；3 = 机制。出图类工作（第 2 层）平时只写或改出图计划（jobs、方案、台账），不询问出图时机；用户明确指示当前工作是出图时，才按计划批量出图（2026-10-26 用户批准）。可见窗口跑、先开出图台、里程碑工作流在跑时不出图等执行约束不变。

| # | 项 | 内部 ID（不改） | 新玩家名 | 新描述口径 | 层级 | 承接阶段 | 依据 / 备注 |
|---|---|---|---|---|---|---|---|
| 1 | 尖刺外装 | `func_spikes`（旧 `org_spine`） | 爆炸反应装甲 | 第 1 层描述（EMG1-TXT-01）：“侧裙上一排方砖装甲块，反伤范围内的攻击者命中时向外起爆，把伤害反给攻击者”（不写“远程攻击不触发”：现判定按攻击者距离 ≤ `ThornsReach` + 双方半径，不区分近战 / 远程，FG19A `func_spikes` 行）；块数机制生效的同一提交换成 FGR-EMG-233 第 6 条的描述（写块数与补块） | 1（文案）+ 2（重出图、视觉 ID、三态外观与供块匣）+ 3（块数机制，FGR-EMG-233） | 文案阶段 1；视觉 ID 阶段 1；机制阶段 1（EMG1-FW-01）；外观按美术计划另开返工清单 | 三层都已批准（第 1、2 层 2026-10-23；第 3 层 2026-10-26 用户批准，第 14 节第 16 条）：`thorns` / `thornsReach` 字段、反伤公式与数值不动（`tools/fgdata_reading.py:383-384`；结算 `Sim/Combat/CombatLogic.Reading.cs:189-216` `ReflectMelee`），加装甲块数、起爆破片与定时补块（FGR-EMG-233）；机制标记 `Thorns` 显示名改“反应装甲”；旧视觉 ID `org/spine`（刺球 `SpikedSphere`，`SimVisualLibrary.cs:78`）换机械命名、旧键留作别名，随重出图一起换（ART-CHANGES 2.4 节）。外观做三态（完整 / 起爆缺块 / 补充中）并画供块匣，写进美术方案与台账（只写计划，出图按本节导语） |
| 2 | 处决 | `fw_execute`、`gene_apoptosis`、标签 `Dark` / 别名 `Apoptosis` | 处决（不变） | “火控实时识别结构完整度低于 15% 的目标，精确打击直接击毁” | 1 | 1 | 别名 `Apoptosis` 只留在数据层（`tools/fgdata_firmware.py:223`） |
| 3 | 喷洒器 | `comp_sprayer`（旧 `org_enzyme`） | 罐弹抛洒器 | “向目标抛出化学罐弹，落地破裂铺开一片”，不再写“喷出一块区域” | 1 文案 / 2 外观 | 文案阶段 1 | 名称 / 描述文本键 `tools/fgdata_reading.py:445-446`（即 `tools/cell_tables/`，0.1 节简写） |
| 4 | 蜂群无人机舱 / 哨戒桩 | `comp_dronebay`（`org_bud`）、`comp_sentry`（`org_mycelium`） | 不变 | 机制已是机械的；视觉 ID `summon/spore`、`summon/mycelium` 换为机械命名，旧键保留为别名 | 2 | 1（视觉 ID）+ 美术计划 | `SimVisualLibrary.cs:97、102`；0.2 实际取哪个模型待核实（底稿 07 §5） |
| 5 | 腐蚀弹头 | `fw_corrode`（`gene_lyso`） | 不变 | 视觉由“刺球”换成战斗部外观 | 2 | 1（视觉 ID）+ 美术计划 | `SimVisualLibrary.cs:61`（`org/lyso` = 刺球）；`gene/lyso` 无对应 case，回退待核实 |
| 6 | 桥接 / 蔓延 | `fw_bridge`（`gene_weave`）、`fw_spread`（`gene_capillary`），标签 `Capillary` | 桥接 / 蔓延（不变） | 桥接：“在结算点与 5 米内最近的导体之间拉一条 3 秒导线：电、热沿它传，同类液体沿它均分；导线兼作拦索，穿过的单位减速”（机制以 FG19A `fw_bridge` 行为准：`prop.conductive` 写端给传导图加一条边）；蔓延：“液体斑块随时间向四周扩散”（真实扩散，取代一次性放大 1.2 倍） | 1 + 3 | 桥接：声明阶段 1 写齐、阶段 1 用现 `Weave` 减速网过渡、阶段 2 完整；蔓延：2（并入物质层） | 底稿 01 D-16；`Woven` 无消费方 |
| 7 | 回收修复 | `fw_reclaim`（`gene_blood`），标签 `Blood`（显示名“回收”） | 回收修复（不变） | “击毁目标后就地拆解它的残骸，废料转成本机维修量”；与拆解钳合并（FGR-EMG-115） | 3 | 2 | 取代按伤害 20% 回血（`CarrierReadings.cs:323、418-419`）；`Blood` 标签从“吸血”改为“可回收残骸”标记；`fw_clock` 误贴的 `Blood` 在 FG19A 去掉（底稿 01 D-13）；回路溶断、连锁锈蚀配料由 FG19B 重定 |
| 8 | 召唤增殖 / 长大 | `SplitOnHit` / `GrowthRate` 的召唤读法 | — | **已核实 0.2 不使用（EMG1-TXT-01，2026-10-28 grep；范围：正式版战斗内核 `Main/Sim/Combat/`、热更层 `Campaign/`、读法源 `tools/cell_tables/fgdata_reading.py`）**：`Sim/Combat/` 对 `SplitOnHit` / `GrowthRate` 零引用（`GrowthRate` 只在旧细胞阶段 `Sim/SimTypes.cs`、`Sim/Jobs/JobZone.cs`、`Sim/SimWorld.cs`）；`Campaign/` 对 `MetabolicSliceBridge` 只有 `Blueprint/MachineLoadoutRegistry.cs:25` 一处注释、无可执行引用；0.2 表驱动读法里召唤载体的 split / scale / grow 已是“无人机命中分出子弹 / 溅射 / 冲击波”（`tools/fgdata_reading.py:83-84、116、172`），旧“召唤物分裂 / 长大”只在旧 `MetabolicSliceBridge`；据底稿 03 §3 推断正式版战斗不走该桥（`Campaign/` 下无可执行引用，但该桥仍被 `Ability/`、`Battle/Feedback/`、`Stage/CellStage/` 等使用），底稿 07 §5 第 8 行记为“旧桥是否仍在 0.2 战斗路径未核实” | 无 | 已核实（EMG1-TXT-01）；结论只限上述范围：旧桥本身仍被 `Ability/`、`Battle/Feedback/`、`Stage/CellStage/` 等旧路径使用，不是全仓无引用 | 以后需要时一律用“批量投放”口径 |
| 9 | 感染（含寄生） | `Status.Infected` / `Parasited`（`Sim/SimTypes.cs:307-316`） | 信号劫持 | 图鉴说明“死亡时生成友方单位”改为信号劫持口径；机制见 FGR-EMG-163 | 1（文本）/ 新机制 | 文本阶段 1；机制阶段 4 | 0.2 玩家端目前不可见：无任何代码设置这两位，只有图鉴字典 `GL/Progression/CodexTaxonomy.cs:58、62` 一条说明（底稿 07 §5.1）；状态位不复用 |
| 10 | 粘合剂 | `fw_adhesive`（`gene_sugarfilm`），标签 `SugarFilm`（显示名“胶膜”） | 粘合剂（不变） | “排出聚合胶，遇酸固化成阻路的胶块” | 1 + 3 | 2（并入“粘滞阻路”，FGR-EMG-086） | 内部名“糖膜”只留数据层 |

**FGR-EMG-231 内部 ID 与命名空间不改**
- 上表所有内部 ID、旧基因 ID、标签 ID、Luban `cell/` 命名空间一律不改（存档与配置键兼容，FGR-EMG-210）；只改文本键的值、显示名、视觉 ID（视觉 ID 新旧并存，旧键作别名）。

**FGR-EMG-232 玩家可见文本禁生物词**
- 扩展 FGT-FW-008：本文新增的全部文本键（`emg.*`、新描述、图鉴、因果链、通知）纳入题材审计，禁用词至少含：细胞、器官、基因、代谢、吞噬、溶血、孢子、菌丝、菌网、凋亡、吸血、感染、寄生、增殖、糖膜、酶。

**FGR-EMG-233 爆炸反应装甲的块数机制（第 11 节第 1 行的第 3 层；2026-10-26 用户批准）**
1. 不改：内部 ID `func_spikes`；字段 `thorns` / `thornsReach` 与数值（固定 4 + 这一击伤害 × 0.5，触及 1.5 米 + 双方半径，`tools/fgdata_reading.py:383-384`）；反伤公式；触发口径——只在即时命中时判定，与现 `ReflectMelee` 的调用点一致（`Sim/Combat/CombatLogic.Reading.cs:184-216`：弹体、重炮、区域、斑块、场、撞击、无人机、回波、破片的命中都不触发；反伤本身不再触发反伤）。旧存档里的库存与蓝图原样有效（FGR-EMG-210）。
2. 装甲块：每台宿主 `emg.era.blocks`（12）块，左右侧裙各一排 6 块，与美术零件 `p_block_01`～`_06`（左件，右件镜像）一一对应。内核按单位存 16 位“块位掩码”（低 N/2 位 = 左裙从前到后，其后 N/2 位 = 右裙从前到后，N = `emg.era.blocks`；初值 12 时即位 0～5 / 6～11；表校验 N 为 2～16 的偶数）和补块计时，追加在阶段 1 Emg 单位段末尾（只追加，FGR-EMG-211）；读到不含这两个字段的短段时取满块、计时 0。内核按“带反伤读法”（`Thorns` 或 `ThornsFlat` > 0）判定宿主是否有块，不判 `func_spikes` ID（FGR-EMG-013）。
3. 起爆：本机的 `evt.hurt` 来源为即时命中、攻击者存活且敌对、处理该事件时仍在触及范围内、块数 ≥ 1 时，依次：
   - 选块（只影响表现与因果链，结算只认块数）：攻击者在本机朝向左侧取左裙、右侧取右裙，在正前 / 正后 ±15° 内取完整块多的一侧（相同取左）；攻击者在本机前半侧取该侧最前一块完整块，在后半侧取最后一块；该侧没有完整块时，按同一规则取另一侧。朝向取内核单位朝向（`CombatKernel.SetFacing` 写入的字段，开工核实字段名）。
   - 扣 1 块，按现公式反伤，数值不变。
   - 放破片：写 `ent.fragment` spawn，片数 = 声明 `amount`（3），从本机朝攻击者一侧的外缘放出，以攻击者方向为中心 ±30° 扇面均布，每片参数见 FG19B 第 2.9 节“爆炸反应装甲起爆”行。它们是 FGR-EMG-114 的普通破片：归属本机，2 代，不执行程序，命中发 `evt.hit`（链深 + 1）；按 FG19B 第 5 节与磁场、推斥 / 牵引 / 涡旋场、明火、水、液氮、玻化层、冰、固态斑块、残骸照常互作，**不设起爆专用规则**。破片对己方是否生效沿用普通破片口径，伤到己方时按 FGR-EMG-184 发友伤通知。破片伤害是新增产物，另计，不并进 `thorns`。（EMG1-FW-01 修复第 1 轮落地：普通破片不分阵营、不打放出它的单位；伤到己方 → 警告级 `friendly_fire` 通知（同类聚合、可定位）+ 因果链“友伤”节点；弹体池满进待生成表顺延，扣块与反伤当步完成。）
   - 同一步多名攻击者：按 `Seq` 逐条扣块，块用完后的不起爆、不反伤。块数为 0：不反伤、不放破片。链深已到 3：照常扣块与反伤，只不放破片（计 `EmgDepthCut`，FGR-EMG-064）。弹体池满：破片按 FGR-EMG-063 顺延，扣块与反伤当步完成。
4. 补块：块数少于总数时，每 `emg.era.refill_seconds`（3 秒）补回 1 块；再次被击不重置计时，满块时计时归零。补位顺序：完整块少的一侧优先（相同取左），该侧从前往后第一个缺位。宿主阵亡后不补；装配变化后新装上的装甲按满块；全部在内核固定步里算，0.5x～3x、暂停、观察 / 不观察结果一致（FGR-EMG-213）。
5. 声明与回滚（FG19A 第 2.1 节 `func_spikes` 行）：读 `evt.hurt` trigger（条件：来源为即时命中、攻击者在触及范围内、块数 ≥ 1）；写 `ent.fragment` spawn 3；反伤沿用 `thorns`。读端在事件族、写端在实体族，写端 `numericOnly = false`，按 FGR-EMG-014 的“读 1 写 1、跨族、非纯数值”口径自查通过（部件本不在准入范围，同标准自查）；两个端口阶段 1 都可用，`stageGate` = 1。`emg.stage` 调回 0 时走旧轨：反伤不限次数、不放破片，外观保持完整态。反伤本身是否发 `evt.hit` 仍按 FG19A 第 8.3 节第 4 条，与本条无关；破片命中一定发 `evt.hit`。EMG1-FW-01 实现时反伤发 `evt.hit`（宿主 = 装甲宿主，不回灌起爆入口），**按推荐默认执行（2026-10-28），待用户确认**。
6. 可读性与文案（B05、B07、B13、B15、B16）：
   - 外观三态逐块显示：完整 / 起爆缺块（该块位只剩焦黑的导轨与卡箍）/ 补充中（下一块从侧裙尾端的供块匣沿导轨滑入，进度 = 补块计时）。块数变化（起爆、补块）走 FGR-EMG-067 的脏列表，热更层只在变化时更新外观；补充中的滑入在表现层按秒数本地插值，不每帧读内核。美术重出前用占位：旧模型 + 块数刻度条（刻度以形状区分完整 / 缺块 / 补充中，颜色为辅），标占位角标（B22，DEBT-EMG1FW01-01）。
   - 起爆有特效、音效钩子与飘字“反应装甲起爆”，同一宿主按每秒 6 条上限聚合（“反应装甲起爆 ×3”，FGR-EMG-181）；块数降到 0 时发一次信息级通知“A 车反应装甲耗尽，3 秒后补回 1 块”（同车聚合，可定位）。
   - 悬停宿主显示“爆炸反应装甲 7 / 12 · 每 3 秒补 1 块 · 下一块 1.2 秒”。
   - 因果链：起爆记为该 `evt.hurt` 链上的“触发”节点，端口 `ent.fragment`，写明宿主与块位（“B 近战命中 A 车 → A 车爆炸反应装甲 · 左裙第 2 块起爆 → 反伤 B → 破片命中 C”）。块位放链记录的附加码；ADR ⑨ 的链记录布局没有附加码时追加 1 字节（链环不进快照、不进 `StateHash`）。
   - 描述文本（文本键，数字从调参键取，不写死）：“侧裙上左右各一排方砖装甲块。反伤范围内的攻击者命中时，离它最近的一块向外起爆：把伤害反给攻击者，并炸出破片。炸掉的块每 3 秒补回 1 块；块用完时不反伤。” EMG1-TXT-01 先换第 1 层描述（不写块数与补块），本条机制生效的同一提交再换成这段，免得描述先于机制。
7. 承接与验收：EMG1-FW-01（阶段 1，`func_spikes` 切声明轨时一并交付）；FGT-EMG-073；三态外观占位登记 DEBT-EMG1FW01-01（卡片草稿第 6.3 节）。

---

## 12. 分阶段交付对照

| 阶段 | 内容 | 包含的需求 | 依赖 | 出口旅程 |
|---|---|---|---|---|
| 1 地基 | 通道模型与声明表、准入、零死对扩展；程序语法（修饰 / 触发 / 继承、容量、带宽）；事件总线（含连锁结算发 `evt.react` 的 `reaction_marktag` 计数，FGR-EMG-084）；实体属性统一、残骸、破片；因果链记录；模糊测试器雏形；生物残留第 1 层文案与视觉 ID；爆炸反应装甲块数机制（第 3 层，2026-10-26 用户批准，随 EMG1-FW-01）；登记缺口 | 001～005、010～021、030～039、044、045、060～068、110～115（115 机制在阶段 2 生效）、180、181、200、201、202、203（场景先建，后续阶段逐步加满载项）、210、211、213、220、221、223（雏形）、230（1～5、8、9 文本）、231、232、233（随 EMG1-FW-01）、193（第 2、3 条：同名部件每台限 1 件、同写 `prop.*` 相加封顶，随 EMG1-FW-01） | M10 收尾完成 | FGJ-EMG-1 |
| 2 世界 | 物质斑块、传导、相变、反应去倍率（含 16 条改写与 2 条装配反应端口化）、场与载体互作、现有区域迁入、场地物长期留存与残骸掩体、首次发现即开放、交互伤害归因、生物残留第 3 层（回收、粘合剂、桥接 / 蔓延）；回改云端 FG10-REACT-01（批次开放 → 首次发现）与 FG10-BOSS-01（中立场地区域 → 物质斑块） | 080～088、090～093、100～103、115、120～122、150、154（残骸与固态斑块的清除工作单与堵路保底，随 EMG2-PERSIST-01 提前）、182、184、190、212、230（6、7、10） | 阶段 1 | FGJ-EMG-2 |
| 3 编成 | 底盘特性（4 条现行 + 3 条预留接口）、跨机协同（留存、中继转发、信号脉冲）、元程序、时间节拍 | 040～043、130～133、140～142、170～172 | 阶段 1、2 | FGJ-EMG-3 |
| 4 长线 | 有限地形改变（冻结桥、熔坑、战痕写入格网）、清除与保底、敌方同程序与劫持、镜像复制、夺控统一、组合图鉴完整界面、三选一 N 提示、部件通道源、重复部件规则、超模奖励、模糊测试器常驻、涌现满载性能场景 | 151～153、154（熔坑填平与战痕清除部分）、160～165、183、191～194（193 第 2、3 条已在阶段 1 交付，此处只做库存流程回归）、222、223（常驻）、230（9 机制） | 阶段 1～3 | FGJ-EMG-4 |
- 新固件落表（FG19A 第 6 节，内容源，否则对应内核能力是“深层可直调”的假功能）：阶段 1 EMG1-FW-02 落 N09～N16（事件补洞 8 条）；阶段 3 EMG3-FW-02 落 N01～N08（元程序）、N30～N32（击杀回传、中继应答、标记广播，`evt.ping` 写者 / 读者）、N42（齐射同步，`tmp.sync` 读者）；阶段 4 EMG4-FW-01 落 N39～N41（`hij.hack` 写者、`hij.hijacked` / `hij.seized` 读者）；N43 接线（`grm.anchor`）随熔合接线实现在 EMG3-FUSE-01 交付。其余 N17～N29、N33～N38 不在 FG-EMG 内，维持建议。每条交付 Luban 行、声明、准入、正常游戏获取来源、文本键与图鉴（FGT-EMG-002、006）；落表前模糊测试器把这几族端口列为“已登记缺口”，不得静默通过（FGR-EMG-015 规则三、FGR-EMG-221）。
  - **EMG1-FW-02 已落地（2026-10-29）**：N09～N16 落表（详见 FG19A 第 6 节注）。FGT-EMG-006 的“来源只在 `stageGate ≤ emg.stage` 时开放”按数据列判：只走声明的固件（`readFields = none`、无旧基因、非混合）在声明未生效时不进杂兵残骸掉落、三选一候选池与数据复原（数据复原 = 用技术数据换刻录数据，按“商店”同口径），也不能装进机器；有旧读法轨的固件（名表 44 条、混合固件）声明未生效时照旧按旧轨结算，来源一直开放（`emg.stage = 0` 回滚时不从掉落里消失）——**按推荐默认执行（2026-10-29），待用户确认**。自动验收：`FgEmgAddonFirmwareSelfCheck`（A 数据 / B 条件场景零死对 / C 来源随阶段开放 / D 负向、存读档、倍速）、`FgReadingMatrixSelfCheck` C2（命中触发的水箱外排）、`FgChannelAdmissionSelfCheck` A（52 条准入）。
  - **EMG3-FW-02 已落地（2026-11-06）**：N01～N08、N30～N32、N42 共 12 条落表（`stageGate = 3`，详见 FG19A 第 6 节注），模糊测试器的 `meta.*`、`evt.ping`、`tmp.sync` 缺口清零（阶段 3 端口只剩 `grm.anchor` 承接 EMG3-FUSE-01）；获取口径同 EMG1-FW-02。自动验收：`FgEmgStage3FirmwareSelfCheck`（A 数据 / B 零死对 / C 来源 / D 协同 / E 齐射与 FGJ-EMG-3 / F 负向、存读档、倍速）、`FgEmgMetaSelfCheck`（正式固件复跑 FGT-EMG-052）、`FgChannelAdmissionSelfCheck` A（64 条准入）。
  - **EMG3-FUSE-01 已落地（2026-11-06）**：N43 接线 `fw_anchorwire` 落表（`stageGate = 3`、能耗 / 表值热量 0、获取口径同 EMG1-FW-02），`grm.anchor` 接通（`EmgCatalog.PendingPorts` 清空）；混合固件展开为 [A, 内置接线, B]（A / B 按 FG19A 第 4.1 节落点丰富度取），`[A, 接线, B]` 与熔合芯片程序逐字节相同；接线编译期把 B 的效果写端复制为 Anchored 尾段（程序标志 HasAnchor，快照格式 19），内核在连锁跳点、反弹点、穿透点、扩散斑块中心、场生成点、能量注入目标内联执行，且只认 A 那一行产生的点（B 自己或第三条同族写端产生的点不算）；其余 9 种落点（含燃迹沿途段点）、场 / 注能的完整落点集与内核在落点上没有执行者的 B 写端（动能注入、伴飞、碎片、事件、属性改写）编译期写原因、不复制、不计热量（FG-GAP-205 / DEBT-EMG3FUSE01-01，承接 EMG4-FUSE-02）；A / B 的“落点更丰富”按单次落点上限比（湮灭镜像因此偏折在前，同第 4.3 节表）；首位 / 末位 / 溢出 / 只有修饰 / 没有落点的接线判无效、写原因、不计接线热量。线索按“两父端口同链同现”：线索端口取父固件写端（不含 grm.mod.* 语法修饰）与节拍读端；程序同现由内核按出手计（ClueMask，刷写截断按留下的指令重算），跨机器同现按规则两端口计（EmgRule.ClueMask），两路走同一个内核计数：出手计过的链规则成立不再计、规则成立同链同步只计一次（快照段 26；剩余近似见 FG-GAP-206 / DEBT-EMG3FUSE01-02）；旧档“反应次数”场次按旧规则分析一次。自动验收 `FgEmgFuseSelfCheck`、`FgFusionSelfCheck`（新口径）。节拍缺省相位（FGR-EMG-171）的“序号”不计接线（内置与独立都不计），熔合芯片、[A, 接线, B]、[A, B] 相位相同（`EmgProgramCompiler.InstrPosition`，验收 `FgEmgFuseSelfCheck` B6）。
- 与用户批准的 F.6 分阶段相比只有一处细化：组合图鉴的“首次发现记录与提示”提前到阶段 2，因为反应去倍率后批次开放要同时退役，否则 FG11-REACT-01 没有开放机制；完整图鉴界面与三选一提示仍在阶段 4。
- 阶段 1 开工前，以 M10 收尾的 FGJ-M10 与全部旧旅程结果作为回归基线；回改后旧旅程里依赖倍率的断言按“预期差异”标注，不算退化（底稿 06 §3）。
- FG-EMG 的 Story 卡片草稿在 [build-variety-theme-fit/](../../../../production/design/build-variety-theme-fit/) 目录另一份文件（同事编写，共 48 张，看板顺序 102.01～102.48，以草稿实际为准），每张卡的“规格”必须点名本表的需求 ID。

---

## 13. 正常游戏基线 B01～B25 适用说明

| 编号 | 类别 | 适用 | 本特性的要求 |
|---|---|---|---|
| B01 | 发现性 | 适用 | 首次发现通知与图鉴（FGR-EMG-183、190）；固件详情显示读 / 写端口；引导钩子事件：`emg_first_program_tree`（第一次打开程序树）、`emg_first_trigger`（第一次组成子弹药）、`emg_first_discovery`、`emg_first_matter`、`emg_first_phase`、`emg_first_relay`、`emg_first_hijack`（内容归 FG15-UX-04） |
| B02 | 输入完整 | 适用 | 程序顺序 = 槽位顺序，沿用电路编辑器与信号核面板的拖拽与键鼠操作；“因果链”键可重绑（FG15-UX-01）；清除永久改变的工作单支持框选批量 |
| B03 | 取消与撤销 | 适用 | 蓝图编辑未保存前可撤销（现机制）；清除 / 填平工作单执行前可取消并全额返还预留材料；战斗中的涌现结果不可撤销（属于世界状态，非玩家操作） |
| B04 | 确认与防误操作 | 适用 | 本特性不新增不可逆的玩家操作；清除残骸等可取消的工作单不弹确认框 |
| B05 | 状态可见 | 适用 | 斑块按物质用形状纹样 + 颜色区分；单位头顶相态图标与累积量进度（最多 4 个图标，沿用 `FG02:131`）；程序树显示容量占用；无人机悬停显示刷写条数 |
| B06 | 原因可解释 | 适用 | 编译原因文本键（FGR-EMG-038）；“未插入 / 未刷写 / 代际已满 / 带宽不足 / 离母机过远 / 劫持上限 / 场上限 / 冻结桥上限”等全部有稳定文本与解决办法 |
| B07 | 反馈三通道 | 适用 | 首次发现、相变、劫持开始 / 结束都有视觉 + 音效 + 文字；音效有文字等价物 |
| B08 | 通知分级与聚合 | 适用 | 新发现 = 信息级；友伤 = 警告级；永久改变堵路 = 警告级（可定位）；同类聚合，有历史 |
| B09 | 暂停、倍速、失焦 | 适用 | 全部在固定步内核，0.5x～3x 结果一致（FGR-EMG-213）；战略暂停中可查看因果链与程序树；慢放只改节奏不改步长（沿用 FG2-FW-04） |
| B10 | 存读档与中断恢复 | 适用 | FGR-EMG-210～212；任意时刻存读档，在飞子弹药、斑块、残骸、事件队列、累积量都恢复且不复制 |
| B11 | 软锁与保底 | 适用 | 永久改变堵路警告与清除（FGR-EMG-154）；冻结桥融化推回陆地；劫持单位定时自毁；物质堆积按寿命衰减；事件队列不会无界增长（FGR-EMG-063） |
| B12 | 空、满、极端状态 | 适用 | 程序为空时武器照常基础攻击；各容量满时的降级可见（FGR-EMG-202）；三选一 N = 0 时显示“暂无新交互”而不是空白 |
| B13 | 信息与数值溯源 | 适用 | 每个效果可展开到因果链；热量分项显示；交互伤害可在统计面板展开到规则与机器 |
| B14 | 图鉴与引导钩子 | 适用 | 组合图鉴（交互条目 + 语法条目）；钩子见 B01 |
| B15 | 可访问性 | 适用 | 物质、相态、场的图示以形状为主、颜色为辅（FG15-UX-02 覆盖物质与场地物）；慢放、镜头推动、闪光、震屏可关；电弧闪光遵守闪光开关 |
| B16 | 本地化 | 适用 | 端口名、物质名、规则名、读法说明、原因、通知、因果链文本全部走文本键（`emg.*`），读法说明由“端口 × 载体”短语生成，中英文都能容纳 |
| B17 | 音频钩子 | 适用 | 物质点燃、相变、电弧、碎裂、劫持有音效钩子；同类音效同时上限沿用提示事件上限（24 / 步）与 FG13 规则 |
| B18 | 规模与性能 | 适用 | 第 10.1 节；O(N) 只在 `Sim/` |
| B19 | 统计与报告 | 适用 | 交互次数、交互伤害占比、最长链深、新发现数进统计面板与离家报告（FGR-EMG-182） |
| B20 | 自动化透明 | 适用 | 程序触发器、规则结算、中继转发、AI 避险教义都在因果链 / 悬停里显示来源（FGR-EMG-180）；中继只转发事件、不替玩家执行未装配的程序（不做智能延续）；不观察时结果一致（全部在内核） |
| B21 | 一致性 | 适用 | 术语表（0.2 节、FGR-EMG-165）；“爆燃”统一用字；图标形状语义与 FG13 一致 |
| B22 | 占位标记 | 适用 | 新物质、相态、破片、残骸的特效与模型首批为占位，调试层与界面角标标记，登记 DEBT 并在 FG-EMG 阶段出口或指定美术 Story 前替换；尖刺装甲重出图前沿用旧图并标占位，爆炸反应装甲三态外观到位前用块数刻度条占位（FGR-EMG-233） |
| B23 | 难度与设置影响 | 适用 | 难度不改通道规则与代价，只按 FG16 改敌人数值；游戏性设置只影响反馈（弹字、慢放、镜头、因果链叠加显示开关）；沙盒（FG12）是否开放容量调节不在本文，默认不开放 |
| B24 | 整个世界同时运行 | 适用 | 家园、前哨、远征队、行进中突袭的涌现都在各地点内核里运行，镜头不在时结果一致；信号跳转后已发射载荷与留存物不变（FGR-EMG-131） |
| B25 | 种子无关性 | 适用 | 斑块、残骸、地面标记都由战斗产生，位置由事件给出，不依赖固定坐标；“可熔地面”“水面”由生成规则标记；永久改变按差异存档（FGR-EMG-153），任意种子成立；模糊测试器用多地点模板与随机种子 |

---

## 14. 待用户确认

| # | 问题 | 本文推荐 | 影响 |
|---|---|---|---|
| 1 | 帧率口径：FG15 FGR-SYS-042 写 60 帧，用户口径 120 帧 | 按 120 帧，第 4 步把 FG15 改为 120 帧并重分预算；冲突登记 FG-GAP-158 待用户确认 | FGR-EMG-200、FG15、FG15-SYS-02 |
| 2 | 熔合去留与定位 | 保留；混合固件 = 一槽两指令（计 2 条容量）；30 条配方保留，线索改为“端口同链同现”；D-09 一层保留（按推荐默认执行（2026-11-05），待用户确认：保留熔合，混合固件一槽两指令、计 2 条容量，30 条配方保留；EMG3-FUSE-01 按此施工） | FGR-EMG-044、FG05、FG02 §3.6、GDD:236、FG16 节奏点“第一次熔合” |
| 3 | 机器固件槽是否在阶段 3 提到 3 | 先不提；阶段 3 用模糊测试器数据再决定（按推荐默认执行（2026-11-05），待用户确认：阶段 3 开工时机器固件槽保持 2、不提到 3，阶段 3 出口按模糊测试数据再提） | FGR-EMG-032、039 |
| 4 | 接入口配额是否随超控阵列等级提升；信号核第 3～5 槽在配额 2 下的作用（待核实） | 配额不动；先核实第 3～5 槽现状 | FGR-EMG-030、032 |
| 5 | 是否在阶段 4 做“固件落格”（DESIGN §5.5 原案） | 不做，线性程序已够（按推荐默认执行（2026-11-10），待用户确认：阶段 4 不做“固件落格”，程序保持线性排列，阶段 4 各卡都不含落格） | FGR-EMG-039 |
| 6 | 物质友伤强度 | 完全中立（`emg.matter.friendly_scale = 1.0`），配合 AI 避险教义与友伤通知 | FGR-EMG-083、088、184 |
| 7 | 冻结从“易伤 +25%”改为“定身 + 受动能碎裂” | 改（带免疫窗，首领按抗性）。**按推荐默认执行（2026-11-02），待用户确认**（EMG2-PHS-01 已实现） | FGR-EMG-101 |
| 8 | 信号劫持：精英 / 首领是否可劫持；时长 30 秒、同时 2 台 | 精英、首领默认不可劫持（按推荐默认执行（2026-11-10），待用户确认：精英与首领入侵抗性默认 1、不可劫持，劫持时按抗性拒绝并写原因；EMG4-HIJ-01 按此施工） | FGR-EMG-163 |
| 9 | 信号离开时，已刷写到无人机上的核心固件指令是否剥离 | 剥离，常规指令保留到实体到期（按推荐默认执行（2026-10-28），待用户确认；EMG1-FLASH-01 已按此实现） | FGR-EMG-037 |
| 10 | 子载荷、元程序重复执行是否各计暴露 | 不重复计，只按根载荷发动计一次 | FGR-EMG-016、FG16 §9 |
| 11 | 船体“流体固件不占配额”的字面含义 | 解读为“取水类写端不计热量、排放量 ×1.5”（按推荐默认执行（2026-11-05），待用户确认：船体在水面上时写水 / 冷却液的指令不计热量、排放量 × 1.5，离水无效；EMG3-CHS-02 按此施工） | FGR-EMG-140 |
| 12 | 术语：余烬主机“槽位劫持”改称“槽位封锁”，“劫持”专指玩家对敌机 | 改 | FGR-EMG-165、FG09、FG11 卡片 |
| 13 | 现有 16 条具名反应的玩家名是否全部沿用（主结果改写后个别名字可能不贴切） | 沿用 ID；名字由 FG19B 逐条提议，不贴切的改名（EMG2-REACT-01 已按推荐默认执行（2026-10-30），待用户确认：脆裂 → 碎裂、粘滞 → 固化；乳化已随 EMG2-REACT-02 按推荐默认执行（2026-10-30），待用户确认） | FGR-EMG-086 |
| 14 | 组合图鉴“极限”奖励给技术数据 20 是否合适 | 给，一次性（按推荐默认执行（2026-11-10），待用户确认：一次根出手链深达 3 或结算 ≥ 12 次交互时记“极限”，每个条目首次记极限时给 20 技术数据、只发一次；EMG4-CODEX-01 按此施工） | FGR-EMG-194 |
| 15 | 远征区域的永久改变是否也写格网 | 待核实承载方式；不承载则只做长期留存（按推荐默认执行（2026-11-10），待用户确认：EMG4-TER-02 开工时核实远征区域是否由 `HomeGridMap` 承载，承载才写格网，不承载就只做长期留存、不写格网） | FGR-EMG-153 |
| 16 | 爆炸反应装甲的“起爆缺块 / 补充中”战斗表现三态，以及“炸掉一块、定时补充”的机制（第 3 层，超出 2026-10-23 已批准的第 1 层改名 / 外观 / 文案） | **已批准（2026-10-26 用户批准）**：三态与“炸掉一块、定时补上”都做。块数决定能否反伤（不是纯表现）：每台 12 块、每次起爆扣 1 块并放 3 片破片、每 3 秒补 1 块、块为 0 不反伤；`thorns` 字段与数值不动。规格 FGR-EMG-233，挂 EMG1-FW-01（不新增卡）；三态外观与供块匣写进美术方案与台账（只写计划） | FGR-EMG-230 第 1 行、233；FG19A `func_spikes`；ART-CHANGES |

---

## 15. 负向与边界矩阵

| 场景 | 期望行为 |
|---|---|
| 程序 5 条以上（混合固件展开后超过容量） | 超出的指令标“溢出”，不编译、不计热量，预览说明 |
| 触发器在 2 代节点里 | 占位但不生成子节点，预览“代际已满” |
| 程序只有触发器，没有下游指令 | 子载荷为该载体的基础子形态，继承上游修饰 |
| 同一节点两条重复判定键完全相同的修饰 / 排放 | 第二条无效，预览“重复无效”；键不同（生效事件、面过滤、延迟不同）的各自结算（FGR-EMG-017） |
| 同一台机器装第二件同名部件 | 蓝图校验拒绝，原因“同名部件每台机器限装 1 件”（FGR-EMG-193） |
| 接入口不在任何源→汇路径上 | 接入固件整体不进程序（沿用 `BlueprintCircuitCompiler.cs:152-155`） |
| 接入中途信号离开 | 已发射载荷按原程序走完；无人机剥离核心指令；武器表重编译 |
| 无人机飞出刷写范围 | 末尾指令暂停，回到范围内恢复；悬停可见 |
| 一步内事件超过预算 | 顺延到下一步，不丢；存档时队列一起保存 |
| 链深到 3 | 不再生成后代，因果链末端写“链深已达上限” |
| 弹体池满时触发器放子载荷 | 生成请求顺延，池有空位再生成 |
| 斑块容量满 | 先合并，再最早同层提前到期；计数可见 |
| 两条规则同时满足 | 只结算优先级最小的一条，其余下一节拍 |
| 己方站进己方导电水洼 | 照样被电（中立），AI 教义默认避开，玩家接入的机器不避；发友伤通知 |
| 冻结单位被反复冰冻 | 退出后有免疫窗，不能永久冻结 |
| 首领被冻结 / 劫持 | 按抗性列；劫持默认不可 |
| 被劫持敌机劫持期满 / 劫持者阵亡 | 定时自毁留残骸；劫持者阵亡时同样立即自毁 |
| 槽位封锁时被封槽里是触发器 | 重编译时视为空槽，下游指令回到上一层节点重新分配；解除后恢复，冷却不重置 |
| 残骸堆满家园出入口 | 警告并标位置；清除工作单可解；残骸不改寻路网格，单位可减速穿过 |
| 冻结桥融化时桥上有单位 | 推回最近陆地，不阵亡 |
| 熔坑出现在建筑格 | 已有建筑不受影响（建筑由热更层管理）；空格不能建造，原因文本说明 |
| 存档读取旧快照（格式 14 / 15） | 旧区域映射为斑块，旧弹体按 0 代根节点；无法映射的保留到期 |
| 旧蓝图读档 | 提示“基于已变化内容编译，请重新编译”；固件 ID 全部仍有效 |
| 规则表里出现固件 ID | 表校验失败，构建不通过（FGR-EMG-013） |
| 某端口只有读者没有写者 | 表校验与模糊测试器报“无源端口”，不得进入里程碑出口 |
| 0.5x～3x 倍速、暂停、观察 / 不观察 | 结果一致（同 `StateHash`） |
| 爆炸反应装甲块数为 0 时又被即时命中 | 不反伤、不放破片；悬停显示“下一块 N 秒”（FGR-EMG-233） |
| 同一步 3 名攻击者即时命中只剩 2 块的反应装甲 | 按 `Seq` 前两名各扣 1 块并被反伤，第三名不触发 |
| 反应装甲的破片伤到近旁己方单位 | 照常结算，发友伤通知（FGR-EMG-184），因果链标“友伤” |

---

## 16. 自动验收与旅程

自动验收全部走 `Assets/Editor/QA/*SelfCheck.cs` + `CellFrameworkValidate.RunAll`（仓库没有 Unity Test Runner 用例，底稿 03 §7）；交付前仍须跑 `bash tools/unity-play-smoke.sh`。每条正向断言配一条排除假阳性的对照（00 契约）。

| 测试 | 内容 | 覆盖需求 | 阶段 |
|---|---|---|---|
| FGT-EMG-001 | 端口注册表与声明表校验：ID 格式、码不重复、外键有效、`(owner, seq)` 唯一、非 owner 列无内容 ID；同一 owner 的全部声明 `stageGate` 相同（整条切轨，FGR-EMG-019） | 010、011、013、019、020 | 1 |
| FGT-EMG-002 | 准入，按对象分阶段（FGR-EMG-014 末条）：阶段 1 判玩家侧全部固件（44 条 + 30 条混合按展开后两条父声明），并构造三条假固件必须被拒——只有 `numericOnly` 写端的、读写都在实体族（读 `prop.mass`、写 `prop.mass`）的、只以恒真事件 `evt.fire` 作 trigger 且没有其他感知读端的；阶段 2 判云端澄净排放的敌方行（随 EMG2-MAT-02）；阶段 3 判本阶段新落表的玩家侧固件（EMG3-FW-02、EMG3-FUSE-01 的 N43）与全量复判（EMG3-FW-01）；阶段 4 判其余敌方行（随 EMG4-HIJ-01）；预制固件（FG08 遗迹、FG13 舰队）在各自承接卡里判 | 014 | 1～4 |
| FGT-EMG-003 | 零死对：端口 × 载体实现完整；固件声明在 5 载体、程序首位 / 末位都有行为指纹差异，部件 / 结构 / 底盘 / 敌方声明只在自身载体或宿主上比开 / 关差异；无源端口为 0；单轨比对：阶段 1～2 每个 owner 同一阶段只走新轨或旧 `readFields` 一条，两轨同时结算即失败；端口表四列与 FGR-EMG-010 推导规则逐行一致 | 010、015、018、019 | 1 |
| FGT-EMG-004 | 规则审计：编译器、`CarrierReadings`、`Sim/Combat/` 源码与规则表无内容 ID 判断（豁免仅 2 条装配反应，阶段 2 后为 0）；回归断言（与 FGJ-M1 同）：铸造重炮 + 过载：首发即触发熔穿过载（溅出熔融金属、目标进入熔穿）、本发积热 65；切割束 + 过载：每发积热 = 基础 + 15，不触发 P03（光束动能 0）（2026-10-27 并入 FG19A §8.1 A14） | 013、021 | 1 |
| FGT-EMG-005 | 现存文案与实现一致：延时引信、追射、分裂、壁撞、磁聚五条固件“描述—行为”一致，每条有“触发”与“不触发”对照（FG-GAP-152～156 描述部分） | 014、019、034 | 1 |
| FGT-EMG-006 | 新固件可获得：FG19A 第 6 节落表的每条新固件至少有一个正常游戏来源（研发节点、掉落池或三选一池），且来源只在 `stageGate ≤ emg.stage` 时开放；未生效的不进掉落表、三选一候选池与商店 | 014、015 | 1 / 3 / 4 |
| FGT-EMG-010 | 程序树：给定 12 组固定程序（含第 3.2 节三个例子），树形、容量占用、继承、溢出、代际已满与期望逐项一致；单位级读端提升用例 `[分裂, 寻的, 贯穿, 过热泄放]`：过热泄放（FG19A N12 `fw_ventarc`，读 `evt.overheat`，`stageGate` = 1；EMG1-FW-02 落表前用自检测试固件行代替）提升到根，根 = 过热泄放 + 分裂、1 代 = 寻的 + 贯穿；另一例根容量放满后被提升指令记溢出（FGR-EMG-031 第 0 步）。不用偏折：`fw_deflect` 的 `stageGate` = 2；同输入同签名 | 030～033 | 1 |
| FGT-EMG-011 | 触发器：每种可触发事件各一例，子载荷在正确位置、份数、伤害比例生成；对照组（同程序去掉触发器）不生成 | 034、035 | 1 |
| FGT-EMG-012 | 刷写带宽：放出无人机直到带宽满，后放者被截断；飞出范围暂停末尾指令，回来恢复 | 036 | 1 |
| FGT-EMG-013 | 信号离开：在飞子弹药走完原程序；无人机剥离核心指令；武器表回本地 | 037 | 1 |
| FGT-EMG-014 | 幂等：同节点键完全相同的重复修饰 / 排放第二条无效；正向：[跳弹, 壁撞] 两种反弹都生效（撞单位改向、撞障碍反弹）；[腐蚀弹头, 酸液] 命中与终结各排一次酸液（阶段 1 按 FG19A 第 9 行“1（过渡）→ 2”：命中只走过渡读法、只断言终结排酸且同装不被吞，命中排酸随阶段 2 恢复为原文断言，DEBT-EMG1E2E01-02；EMG1-E2E-01 按推荐默认执行（2026-10-30），待用户确认）；[电弧, 标记跳转] 跳数取大、先跳已标记目标且每跳仍注电；元程序复制是唯一的同键多次结算 | 017、040 | 1 / 3 |
| FGT-EMG-015 | 修饰读端：霰射（`evt.fire`）在出手时写入、跳弹（`evt.hit`）只在命中时生效，二者都不产生额外结算、不放子载荷；被继承到子载荷时读端一并带上 | 012、033 | 1 |
| FGT-EMG-016 | 弹道修饰内核动词：9 个非纯数值修饰 × 5 载体各一例，与“去掉修饰”对照行为不同；含“反弹撞残骸”用例 | 015、018、033、035 | 1 |
| FGT-EMG-017 | 热量与暴露：固定 6 组程序逐项核对热量分项（指令、声明、触发节点、子载荷份数、复制 / 循环倍数）与预览一致；子载荷与元程序重复执行不重复计暴露；对照组去掉触发器后热量下降 | 016、042 | 1 / 3 |
| FGT-EMG-018 | 程序树预览：12 组固定程序的预览与 FGT-EMG-010 的树逐项一致；八个原因键（FGR-EMG-038 六个 + `table_full` + `stale_content`）都出现，且按提示操作后可恢复（`flash_truncated` / `flash_range` 在 EMG1-FLASH-01 落地前以注入夹具验证，FLASH-01 补真实触发与恢复）（卡片草稿 EMG1-UX-01 原写的“建议新增 FGT-EMG-015”与本表已有的 015 撞号，以本号为准） | 038 | 1 |
| FGT-EMG-020 | 事件总线：29 条事件各有触发用例与“不该发”对照；按需发事件（无监听不入队）；命中即结束的载荷在命中同一步也发 `evt.expire`（`Code` = 命中）；阶段 1 的 `evt.react` 生产者 = 连锁结算：`fw_marktag` 跳到已标记目标时发一次、`reaction_marktag` 计数 +1，没有已标记目标时不发不计（对照），旧 `DetectMarkJump` 不重复计数 | 060～062、084 | 1 |
| FGT-EMG-021 | 预算与顺延：一步灌入 2000 条事件，全部在后续步处理完、无丢失、顺序按 `Seq`；存档读档后队列一致 | 063 | 1 |
| FGT-EMG-022 | 链深与扇出：链深 3 截止并计数；扇出 8 截断 | 064、065 | 1 |
| FGT-EMG-023 | 因果链记录与计数：链继承、合并斑块的归属取舍、脏列表只含本步变化、链环不进 `StateHash`；“因果链”临时默认键按下即打开叠加、重绑后新键生效、同上下文无冲突 | 067、180、181 | 1 |
| FGT-EMG-024 | 战斗中查看：悬停斑块 / 残骸 / 相态图标显示“是什么、谁造成、接下来会怎样”三段文本；因果链键在战略暂停中可用；首次交互慢放只在镜头看着该地点时触发，镜头不在时不慢放（对照） | 180、181 | 1 / 2 |
| FGT-EMG-030 | 规则表形状：每行主结果 ∈ S / T / B / P、产物在封闭清单、附带倍率 ≤ 上限；16 条现反应 ID 与 `StableKey` 未变 | 084～086 | 2 |
| FGT-EMG-031 | 物质行为：17 种物质各一例排放、沾染、到期；合并与容量降级；中立（己方也沾染） | 080～083 | 2 |
| FGT-EMG-032 | 5 条提案定稿反应：爆燃燃烧区、导电水洼连锁电击（含己方）、冻结碎裂破片、蒸汽烟幕失锁、聚合胶遇酸阻路；每条有“只有一种配料不发生”的对照；阻路断言（ADR-EMG-001 ⑯）：固化胶块不可进入、生成时圈内单位被推到边缘、后续单位绕行，离地单位不受阻 | 086、093、102 | 2 |
| FGT-EMG-033 | 传导：电沿 3 块相连水洼传到第 3 块里的单位，断开一块则传不到；热点燃相邻油斑块；5 块相连油斑块全部被点燃，且因果链深度不超过 3（原地转化 / 热交换不加链深） | 061、064、090～092 | 2 |
| FGT-EMG-034 | 相变：7 个累积量的进入、退出、免疫窗、抗性 | 100～103 | 2 |
| FGT-EMG-035 | 区域迁移等价：迁移前后 FGJ-M6 火墙、管线泄漏遇火烧产线、洗礼塔灌注的结果一致；酸池（喷淋池）打己方炮塔 / 打建筑，迁移前后一致（中立斑块不得因复用中立区域分支而跳过炮塔与建筑，FGR-EMG-083） | 083、087、150 | 2 |
| FGT-EMG-036 | 场与载体：穿过电晕场的弹体带电、穿过烟失锁 0.5 秒、穿过蒸汽失锁 0.3 秒、撞玻化层反弹、穿过磁场偏转 | 120～122 | 2 |
| FGT-EMG-037 | 实体与残骸：场推动 6 种实体；斥力震波炮（原推铲）推残骸撞敌产生 `evt.impact`；残骸挡弹、崩解为碎屑；回收修复与磁力撕裂臂拆残骸；外部血量单位（己方机器、首领）经热更层阵亡也生成残骸且只生成一次、击杀者不为 0，直接击毁首领后不被下一次血量同步复活 | 110～115 | 1 / 2 |
| FGT-EMG-038 | 交互伤害归因与友伤通知：规则产物造成的伤害按因果链平分给链上各台机器、按 `StableKey` 统计；己方被己方物质 / 能量 / 破片伤害时出警告级聚合通知并可定位 | 182、184 | 2 |
| FGT-EMG-039 | AI 避险：AI 驾驶的己方机器绕开己方带电水洼和明火，接入的机器不绕；因果链 / 悬停显示“由教义触发”；关闭教义后不绕（对照）；玩家显式移动命令穿过危险斑块时路径不被改写、只给一次警告 | 088 | 2 |
| FGT-EMG-040 | 存读档往返：任意时刻（在飞子弹药、斑块、残骸、累积量、队列）`StateHash` 一致，不复制不丢失 | 210、211、213 | 1 起每阶段 |
| FGT-EMG-041 | 迁移：v2 旧档读入后 schema 仍为 2、新增字段取缺省（语法发现记录为空、`ReactionFirstTriggers` 原样）且行为正确；旧快照格式 14 / 15 读入；旧蓝图提示重编译且固件全部有效 | 211、212 | 2 |
| FGT-EMG-042 | 确定性：0.5x～3x、暂停、观察 / 不观察、不同线程数结果一致 | 213 | 1 起每阶段 |
| FGT-EMG-050 | 底盘特性：9 条特性（含六足、飞行、船体、巨像、掘进，均已开放）各一例与对照；固件读 `chs.airborne` 对悬浮与飞行同样生效 | 140～142 | 3 |
| FGT-EMG-051 | 跨机：A 铺油、B 点火的因果链同时记两台；中继转发只对白名单事件的 trigger 读端生效（`evt.fire` 读端不被转发，对照）、限流；信号脉冲跨机触发 | 130～133、180 | 3 |
| FGT-EMG-052 | 元程序：6 条指令各一例（含 5 载体读法）、嵌套顺序、上限与热量 | 040～043 | 3 |
| FGT-EMG-053 | 节拍：周期与相位、相位对齐齐射、倍速下拍序一致 | 170～172 | 3 |
| FGT-EMG-054 | 熔合：混合固件一槽两指令、计 2 条容量；内置接线在每个落点执行 B 的效果写端；独立接线（N43 `fw_anchorwire`）：`[A, 接线, B]` 与对应熔合芯片的接线结果相同（等价），独立接线另占 1 条容量；落点数受 `emg.fuse.anchor_max` 限制；每处接线编译期计 `emg.fuse.anchor_max` × `emg.fuse.anchor_heat`（初值 4 × 1）热量、预览分项显示，不按实际落点数计（ADR-EMG-001 ②、FGR-EMG-016）；对照：去掉接线的 `[A, B]` 只在节点结算点执行 B；熔合线索按“两父端口同链同现”计数；旧存档的混合固件实例全部仍有效 | 044 | 3 |
| FGT-EMG-055 | 单轨比对（全量）：阶段 3 起 `stageGate ≤ 3` 的 owner 全部单轨，同一 owner 新旧两轨同时结算即失败 | 019 | 3 |
| FGT-EMG-060 | 地形，按对象分阶段：阶段 2（随 EMG2-PERSIST-01）——家园 / 前哨的残骸与固态斑块长期留存、下次突袭仍在、清除工作单可取消并全额返还、堵路警告可定位，固态斑块不可进入、生成时圈内单位被推出；阶段 4——冻结桥通行与融化推回；熔坑不可进入、寻路镜像增量更新后单位绕行、读档后镜像改动重放一致、可填平；战痕写入格网差异存档并在下次载入时还原 | 102、150～154 | 2 / 4 |
| FGT-EMG-061 | 劫持与夺控：劫持阈值、时长、上限、带宽；劫持后掉落与击杀计数只结算一次（期满自毁时）、攻城 / 突袭队伍对账不出错、劫持体无命令时仍跟随劫持者作战、期满自毁才发击杀事件；槽位封锁时程序重排与解除恢复；三类共用事件；四类护盾节点各自只被 FGR-EMG-161 表中端口破坏，其余端口无效（对照） | 160～165 | 4 |
| FGT-EMG-062 | 获取驱动：首次发现只提示一次；三选一 N 的计算与“只给信息”（三个候选展示一致）；重复部件只加库存；同名重甲装第二件被蓝图校验拒绝并给原因；货舱 + 重甲的 `prop.mass` 相加且不超合计上限；阶段 1 只跑“同名重甲装第二件被拒”与“`prop.*` 相加封顶”两项（随 EMG1-FW-01，FGR-EMG-193 第 2、3 条） | 190～194 | 1 / 2 / 4 |
| FGT-EMG-063 | 组合图鉴：每条具名交互一个条目（两侧端口、主结果、首次因果链快照、次数），未发现显示剪影与通道类别提示；“极限”标记与首次奖励只给一次；图鉴只记发现、不给数值加成 | 183、194 | 4 |
| FGT-EMG-070 | 模糊测试器：固定用例集零崩溃、零卡死、零死指令、确定性与存读档一致、帧耗在预算内；输出新颖度报告 | 220～223 | 1 起，阶段 4 常驻 |
| FGT-EMG-071 | 性能（预算按全部已载入地点之和，满载场景为多地点）：阶段 1 判 FGR-SYS-043 旧场景对 M10 基线退化 ≤ 10%、涌现满载场景只判绝对预算并存为基准；阶段 2 起两场景都判绝对预算且对上次退化 ≤ 10%（FGR-EMG-203） | 200～203 | 1 起每阶段 |
| FGT-EMG-072 | 题材审计：新文本键无禁用生物词；第 11 节文案已换 | 230～232 | 1 / 2 |
| FGT-EMG-073 | 爆炸反应装甲（2026-10-26 用户批准）：满块 12 时被触及范围内的敌人即时命中 12 次，每次扣 1 块、反伤值等于旧公式（4 + 伤害 × 0.5）、各放 3 片破片且破片命中发 `evt.hit`；第 13 次不反伤、不放破片（对照）；等 3 秒补回 1 块后能再起爆 1 次；同一步 3 名攻击者按 `Seq` 扣块；弹体命中、触及范围外的即时命中、反伤命中都不扣块（对照）；链深 3 时扣块并反伤、不放破片；选块：攻击者在左侧时左裙从前往后起爆，左裙空了改用右裙；因果链写明宿主与块位；块位掩码与补块计时存读档往返一致、0.5x～3x 一致；`emg.stage = 0` 时回到旧轨（不限次数、不放破片，对照）；块数只在变化的步进脏列表；描述文本与行为一致；阶段 2 起补一例：破片穿过磁场被弯向场心（FG19B 第 5 节 `fieldrule_magnet_payload`） | 233、114、184 | 1 / 2 |

旅程（每阶段出口，从主菜单正式入口跑；新建 `Assets/Editor/JourneyBots/` 下对应机器人）：
- **FGJ-EMG-1（地基）**：新建存档 → 编一台 AI 机器 `[分裂, 漏油]`，看到每颗子弹药各漏一摊油 → 信号核 1 号槽放延时引信，接入该机器，预览程序树显示机器固件被装进子弹药 → 开火，看到飞行中空爆 → 打开因果链查看来源 → 离开，在飞子弹药走完 → 存档读档一致。反向：程序溢出、代际已满、带宽截断的原因文本出现且可恢复。
- **FGJ-EMG-2（世界）**：A 车铺油、B 车点火形成燃烧区 → 冷却液水洼通电，敌人连锁被电，己方误入时出现友伤通知 → 冻结敌人后重击碎裂成破片 → 第一次触发时“新发现”提示与图鉴解锁 → 家园突袭后残骸与冷渣留在防线前，下次突袭仍在。反向：斑块容量满的降级可见；旧档读入后行为与迁移等价。
- **FGJ-EMG-3（编成）**：履带车把燃烧区拖成火线；悬浮车跨过燃烧区不受伤；中继机器在友机命中时放电；两台节拍机器相位对齐打出齐射；`[若目标被标记, 复制, 分裂]` 命中已标记目标放两组子弹药。反向：中继限流、元程序上限的原因文本。
- **FGJ-EMG-4（长线）**：劫持一台敌机并看它带原生程序作战、期满自毁 → 冰冻水面过桥、融化时单位被推回陆地（只在水面地形已落地时；未落地时这一步移出本旅程，随 FG18-SEA-01，FGR-EMG-151）→ 熔坑出现并由工作单填平 → 三选一显示“可产生 N 种新交互” → 重复拿到同一作战组件只多一件库存 → 模糊测试器常驻跑通。反向：永久改变堵路警告；槽位封锁后程序重排并恢复。

---

## 17. 人工体验审核

1. 第一次看到子弹药带着机器自己的固件炸开时，玩家能不能说出“是我插进去的引信把它的程序装进了子弹药”？
2. 一条连锁结束后，玩家能不能不看说明、只看因果链说清“为什么会这样”？——要的是“意外，但看得懂为什么”。
3. 拿到一条新固件或新部件时，玩家是不是马上想去试它能和手上的东西碰出什么？三选一的“N 种新交互”有没有让选择更有意思，而不是变成“选 N 最大的那个”？
4. 换一台底盘，同一套固件的玩法是不是真的变了？
5. 友伤是“有趣的代价”还是“烦人的惩罚”？AI 避险教义够不够？
6. 默认缩放下，能不能一眼分清油、水、酸、冰、明火、烟这些斑块？

---

## 18. 数值初值（调参键，进 `fg.TbHomeTuning`，键前缀 `emg.`）

| 键 | 初值 | 键 | 初值 |
|---|---|---|---|
| `emg.heat.trigger_gen` | 2（每个触发节点 × 子代号） | `emg.heat.per_child` | 1（每份子载荷） |
| `emg.heat.loop_factor` | 2 | `emg.heat.cool_ratio` | 0.5 |
| `emg.trig.max_children` | 4 | `emg.trig.max_per_host` | 3 |
| `emg.trig.beam_interval` | 0.5 秒 | `emg.tree.max_payloads` | 16 |
| `emg.sub.dmg_ratio` | 0.5 | `emg.flash.bandwidth` | 8 条 |
| `emg.flash.range` | 8 米 | `emg.flash.step` | 4 米 |
| `emg.meta.repeat_gap` | 0.1 秒 | `emg.meta.max_exec` | 4 |
| `emg.meta.loop_period` | 0.5 秒 | `emg.meta.loop_max` | 8 |
| `emg.meta.loop_anchor_seconds` | 2 秒 | `emg.meta.defer_seconds` | 1 秒 |
| `emg.meta.defer_total_max` | 3 秒 | `emg.bus.per_step` | 512 |
| `emg.bus.capacity` | 16384 | `emg.bus.max_fanout` | 8 |
| `emg.chain.ring` | 256 | `emg.patch.capacity` | 1024 |
| `emg.patch.tick` | 0.25 秒 | `emg.patch.merge_overlap` | 0.5 |
| `emg.patch.hash_cell` | 4 米 | `emg.persist.patch_max` | 128 |
| `emg.matter.friendly_scale` | 1.0 | `emg.rule.capacity` | 256 |
| `emg.react.side_mult_cap` | 1.25 | `emg.conduct.tick` | 0.25 秒 |
| `emg.conduct.falloff` | 0.7 | `emg.conduct.max_hops` | 6 |
| `emg.conduct.q_min` | 0.05（FG19B 第 9 节第 11 条） | `emg.impact.v_min` | 4 米 / 秒 |
| `emg.push.d_min` | 0.5 米 | `emg.field.capacity` | 64 |
| `emg.smoke.lockloss_seconds` | 0.5 秒 | `emg.wreck.capacity` | 256 |
| `emg.wreck.seconds` | 90 秒（野外） | `emg.wreck.hp_ratio` | 0.5 |
| `emg.wreck.slow` | 0.5 | `emg.reclaim.max_ratio` | 0.15 |
| `emg.push.knock_seconds` | 0.2 秒（击退等效用时：位移 ÷ 用时 = 撞击速度；EMG1-ENT-01 新增，按 FG19B §6.3 反推，待用户确认） | `emg.push.ref_mass` | 10（斥力震波炮（原推铲）推动残骸的参考质量：速度 × 10 ÷ 残骸质量；同上） |
| `emg.relay.range` | 12 米 | `emg.relay.per_second` | 4 |
| `emg.hijack.seconds` | 30 秒 | `emg.hijack.max` | 2 |
| `emg.hijack.hp_ratio` | 0.3 | `emg.tempo.beat` | 0.5 秒 |
| `emg.trait.track.step` | 1.5 米 | `emg.trait.track.share` | 0.1 |
| `emg.trait.wheel.share` | 0.3 | `emg.trait.wheel.seconds` | 12 秒 |
| `emg.trait.legged.step` | 0.8 秒 | `emg.trait.air.radius` | 0.6 |
| `emg.trait.hull.amount` | 1.5 | `emg.terrain.bridge_max` | 8 |
| `emg.terrain.pit_max` | 8 | `emg.terrain.marks_max` | 64 |
| `emg.codex.extreme_count` | 12 | `emg.codex.extreme_reward` | 20 技术数据 |
| `emg.fuse.anchor_max` | 4（接线每次结算最多接的落点数，独立接线与熔合内置接线共用，FG19A 申请 B3） | `emg.fuse.anchor_heat` | 1（接线每个落点的热量） |
| `emg.part.prop_sum_cap` | 1.0（不同部件同写一个 `prop.*` 的合计上限 +100%） | `emg.stage` | 0（运行时总开关：已生效的 FG-EMG 阶段 0～4；与声明 `stageGate` 共同决定走新轨还是旧 `readFields`，回滚时调低，ADR-EMG-001 ⑮） |
| `emg.patch.world_capacity` | 2048（全世界斑块总上限；热更层在地点载入 / 卸载时按已载入地点数重分各地点 `emg.patch.capacity`，FGR-EMG-202、ADR-EMG-001 ⑬） | `emg.bus.world_per_step` | 768（每世界步全部地点总线处理条数之和；同法重分各地点 `emg.bus.per_step`，FGR-EMG-202、ADR-EMG-001 ⑬） |
| `emg.patch.site_home` / `emg.patch.site_minor` | 512 / 256（家园 / 室内场地的斑块容量；远征地点 = `emg.patch.capacity`；地点载入 / 卸载时按世界级总上限扣减后者，ADR-EMG-001 ⑬ 分摊表，FG15-SYS-02 落地） | `emg.bus.site_home` / `emg.bus.site_minor` | 128 / 64（家园 / 室内场地每步总线条数；远征地点 = `emg.bus.per_step`；同上） |
| `emg.friendly.notify_seconds` | 1（同一受伤者 + 留下者 + 来源的友伤通知最短间隔，游戏秒，EMG2-DISC-01） | | |
| `emg.era.blocks` | 12（爆炸反应装甲每台总块数，左右侧裙各 6；2～16 的偶数，FGR-EMG-233，2026-10-26 用户批准） | `emg.era.refill_seconds` | 3 秒（每补回 1 块的间隔，FGR-EMG-233） |
| `emg.persist.clear_seconds` | 6 秒（清除工作单到现场后的工时，EMG2-PERSIST-01） | `emg.persist.clear_scrap` | 2（开单预留废料，完工才消耗） |
| `emg.trait.legged.splash` | 0.15（震地从脚下液体斑块溅出的份量比例，EMG3-CHS-02） | `emg.trait.legged.dust` | 0.5（震地不在液体里时扬起的粉尘份量，EMG3-CHS-02） |
| `emg.terrain.pit_radius` | 1.5 米（熔坑半径，EMG4-TER-01 新增，待 FG15-BAL-01） | `emg.terrain.pit_gather` | 3 米（熔融金属 / 酸“同一位置”累计的合并半径；已有熔坑这么近不再累计，EMG4-TER-01 新增） |

- 上面两个世界级键由 ADR-EMG-001 ⑬ 提出、在本节正式登记（ADR 第 0 节“只新增 `emg.stage`”一句随之修正）；地形上限一律用本表的 `emg.terrain.pit_max` / `emg.terrain.bridge_max`，不另起 `emg.ter.*` 键名。FG19B 第 10 节另有本附录专属调参键（`emg.patch.per_step`、`emg.patch.reserve_world`、`emg.conduct.max_visits` 等），不与本表重复。
- `emg.era.*` 两个键（2026-10-26 用户批准第 3 层后新增）用调参键、不在 `fg.TbCombatComponent` 加列：只有一个组件用，加列要给全部组件行填值并改 `check_luban`；内核按“带反伤读法”生效，与组件 ID 无关（FGR-EMG-013）。破片片数在声明 `amount`，每片参数按 FG19B 第 10 节的做法（破片与系数不另设调参键）放 `fg.TbEntityProfile`（FG19B 第 2.9 节），不另设键。

物质属性、规则阈值、相变阈值、破片参数、材质默认值的数值在 FG19B；固件声明幅度在 FG19A。全部初值由 FG15-BAL-01 依据模糊测试器与试玩数据调整。

---

## 19. 缺口登记建议（第 4 步登记；合并云端 M10 后登记册已占到 FG-GAP-151——云端 147、本机 M9 148～151——从 FG-GAP-152 起）

| 建议编号 | 玩家会遇到什么 | 承接 |
|---|---|---|
| FG-GAP-152 | 延时引信描述“先飞一段再按定时分裂”，实际是命中点 0.6 秒后回波 + 命中时分裂（`GL/MetabolicSlice/ContentCatalog/GeneCatalog.cs:173-176` vs `tools/fgdata_firmware.py:81-83`） | FG-EMG 阶段 1（`evt.timer` 触发器） |
| FG-GAP-153 | 追射描述“命中后立刻补一发”，实际是 0.1 秒后 50% 回波；`FeedbackHit` 标签在游戏 C# 里没有定义与消费方，只在 `ComposeEngine/.../FeedbackLoop.cs:23` 写入 | FG-EMG 阶段 1 |
| FG-GAP-154 | 分裂描述“两枚次级弹”，表值与读法都是 3 枚（底稿 01 D-01） | FG-EMG 阶段 1（FG19A 改文案或表值） |
| FG-GAP-155 | 壁撞描述“只认墙体、撞击点冲击伤害”，实际与跳弹相同；`WallImpact` 无消费方（D-03） | FG-EMG 阶段 1（`evt.impact`） |
| FG-GAP-156 | 磁聚描述“弹道被拉向一点”，实际是更弱的牵引占位（D-04） | EMG-1 描述（EMG1-FIX-01 先把描述改到与现行为一致）/ EMG-2 机制（EMG2-FLD-01，`fld.magnet`） |
| FG-GAP-157 | 机器武器只有即时命中或重炮，生成飞行弹体只给炮塔与突袭者（`GL/Campaign/Combat/CombatSite.cs:691`、`:708`），写着弹道行为的固件（寻的、曲射、乱流等）装在机器上看不到弹道（ADR-EMG-001 事实 1.5；底稿 01 D-05、D-07、D-08） | FG-EMG 阶段 1（EMG1-TRIG-01 根载荷按需实体化、EMG1-GRM-01 弹道修饰内核动词） |
| FG-GAP-158 | 帧率口径冲突：FG15 FGR-SYS-042（`FG15:106-110`）写推荐配置 60 帧，用户口径最低 120 帧；3x 倍速是否同守 120 帧未定（FGR-EMG-200、ADR-EMG-001 ⑬） | 第 4 步按用户答复改 FG15（第 14 节第 1 条）；FG15-SYS-02 汇总验收；状态 Open（待用户确认），最迟 M15 |
- 已有缺口：FG-GAP-052（脆裂无源）由 FGR-EMG-093 + 086 关闭；FG-GAP-053（蒸汽、粘滞无增益）由 FGR-EMG-086 关闭；FG-GAP-054（跨阵营批次无承接）由 FGR-EMG-190 关闭；三条承接改为 FG-EMG 阶段 2。
- 底稿 01 §5 其余中严重度条目（D-05～D-17）由 FG19A 逐条处理，不另开缺口（D-05、D-07、D-08 的共同根因“机器武器没有飞行弹体”已并入 FG-GAP-157）；FG19A 判定为“需代码”的再登记，与 157 重合的合并。
- 编号以合并当天的实际最大号为准顺延，本表编号只是建议。撞号时，本文、FG19A、FG19B、ADR-EMG-001、卡片草稿、落地手册、修改清单里写死的 FG-GAP-152～158 统一顺延（清点命令见修改清单 0.1 节）。阶段 1 出口口径：152～155、157 关闭（Closed），156 只关描述部分（机制随 EMG2-FLD-01），158 待用户确认。
