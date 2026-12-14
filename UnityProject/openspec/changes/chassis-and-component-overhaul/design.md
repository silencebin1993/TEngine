## Context

本项目（ProjectA 0.2，Unity 6000.3 + TEngine + HybridCLR + Luban）采用严格的 `Main/Sim`（AOT/Burst 零 GC 确定性模拟）与 `HotFix/GameLogic`（热更表现与战役管理）分层架构，并通过 FG19 涌现端口总线驱动物理场、物质斑块与能量反应。
前期调研与三方反证审计（`game-designer`、`silent-failure-hunter`、`csharp-reviewer`）已证实当前体系存在结构性瓶颈：战斗内移速/HP 被写成全局常量（`CombatSite.cs:600-601`）、寻路类别上限仅 4 位、32 位 `CombatUnitFlags` 已占满、`EmgUnitState` 距 K1 108B 预算仅余 6B、副槽组件未接入 `AddInnate` 且多处存在被掩盖的真 Bug（推铲场被 `knockback` 吞掉、重炮伤害写死 55、冲刺器仅地面窄窗生效等），以及 3D 挂点硬套车顶法兰/车头撞脸问题。

## Goals / Non-Goals

**Goals:**
- 建立 8+1 通用车体矩阵与 `fg.TbChassis` 真属性底座，同步将 `NavCell` 扩位为 `ushort` 以支撑平地、两栖（悬浮）、攀爬（六足）、水路（船体）并行分流；
- 保留并彻底重塑 `chassis_hull`（船体：封闭破浪舰首 + 水上泵水直冷 ×2.5），激活纯六足无轮（`chassis_legged`）、真 `IsAir` 飞行（`chassis_air`），新增巨像（`chassis_colossus`）与掘进（`chassis_burrow`）；
- 严守 `FGR-EMG-210` 不改 32 个内部 ID，完成 8 件主武器与全套功能/结构副槽的机制换魂，并一次性修掉 5 项存量代码 Bug 与 3 处 `FGR-EMG-013` ID 硬编码盲区；
- 在 3D 规范层彻底删除 `skt_mod_front` 与中线 `skt_func`，统一为车顶转塔 + 成对侧挂 + 顶后平台 + 成对侧裙。

**Non-Goals:**
- 不在本变更中重写教学/引导系统；
- 不修改现有内容 ID、标签位号或 `cell/` 命名空间（`FGR-EMG-210`）；
- 不将功能槽或结构槽纳入 `EmgProgramCompiler.AddInnate` 的 3×3 电路编译（避免死指令膨胀与 Fuzzer 死对爆炸）。

## Decisions

### 1. 寻路层从 `byte` 升级为 `ushort`（`NavTypes.cs` / `NavGrid.cs` / `NavKernel.cs`）
- **决策**：将每格地形/占用字节由 `byte`（4 位代价 + 4 类别掩码）扩展为 `ushort`（低 8 位阻挡掩码 `MaxClasses=8`、`BlockAll=0xFF`，高位存 1~15 通行代价），并升 `NavConst.FormatVersion` 2→3（保留 v1/v2 兼容反序列化分支）。
- **理由**：现有 `MaxClasses=4` 中 0/1 已被己方/敌方普通单位占用，仅剩 2 个槽位，无法同时容纳“悬浮两栖 + 六足攀爬 + 船体水路”。升为 `ushort` 后一次解决全部移动形态扩充。
- **替代方案**：放弃船体或与悬浮共用同一寻路位——已否定，因为用户明确要求保留船体且船体与悬浮的深水/干地通行边界互斥。

### 2. 巨像与掘进状态存放在稀疏 `EmgTraitRun`（段 22）而非 `EmgUnitState` / `CombatUnitFlags`
- **决策**：`EmgUnitState` 当前已占 102B（距 K1 108B 硬顶仅差 6B），且 32 位 `CombatUnitFlags` 已无空闲位。因此巨像的静止计时/`Braced` 标志与掘进的 `Buried` 潜地状态全部存入稀疏表 `EmgTraitRun`（仅相关底盘单位分配一行），并由统一函数 `IsTargetableForFoe()` 裁决敌方不可锁定，友方治疗/维修束保持可锁定。
- **备选方案**：将 `CombatUnitFlags` 扩展为 `ulong` 64 位——未采纳，因为会连带改动大量二进制序列化与位掩码校验且增加每单位常驻内存。

### 3. 副槽机制走 `Main/Sim` 内核原生端口驱动，不扩 `AddInnate`
- **决策**：仅主武器继续通过 `EmgProgramCompiler.AddInnate` 编入 3×3 电路；功能组件（`func_dash` 相位冲刺、`func_marker` 群体标记、`func_spikes` 远程/近战主动防御）与结构模块（`struct_armor` 全向真减伤、`struct_armor_skirt` 随朝向偏转盾、`struct_fin` 过热自动排冷却液）由 `Main/Sim` 内核读取 `EmgCatalog` 端口参数原生执行，同时清理掉原本无效的伪声明。
- **理由**：`AddInnate` 与 `WithPartField` 目前仅针对主武器设计，硬扩至副槽会导致多槽位覆盖写及 `EMG1-FUZZ-01` 死指令爆炸，且违背电路带宽初衷。

### 4. `EmgCatalog` 零 GC 查询重载与内核步骤时序
- **决策**：为 `EmgCatalog.PartWriteAmount` / `PartReads` 新增零 GC 的 3 槽位查询重载，避免战斗热路径每次 `new HashSet`；由于 `StepMatter` 早于 `StepChassis` 且受 K4 同拍限制，过热排冷却液、破土碎屑与气垫排液的斑块验收按“次拍生效”口径测试。

### 5. 3D 成对侧挂与去车头挂点
- **决策**：删除 `skt_mod_front` 与中线 `skt_func`；`skt_mod_l/_r` 与 `skt_func_l/_r` 采用“单件装备 = 左右成对实例化镜像模型”；船体废除旧登陆跳板改为封闭破浪舰首；六足改纯足无轮并上移侧挂至背甲斜肩。

## Risks / Trade-offs

- **[Risk] `NavCell` 升为 `ushort` 后，所有读取旧 `byte[]` 地形码与 `NavKernel` 块数组的接口需同步改造** → Mitigation：先抽离热更 `NavService` 包装与 `SiteGen` 网格生成，保证 `NavGrid` 接口一次性替换并跑通旧版 v1/v2 读档单元测试。
- **[Risk] 原子自检互锁（`TRAIT_KINDS`、`RuleAudit Traits.Length==7`、`ReservedSelfCheck`、`Admission`、`L1458` 正则）导致中间提交校验失败** → Mitigation：在 `tasks.md` 中将配置表枚举扩容、内核 `EmgTraitConst.Count` 与自检断言更新绑定在同一原子工作包内执行。
- **[Risk] 现有 `mch_player_wheeled_base.prefab` 与 15 张已建资产卡及 `art_mech11.py` 存在旧前挂参考** → Mitigation：在 3D 规范重构任务中同步清理 `art_mech11.py` 与 `blender_assemble.py` 的前挂校验并安排轮式/船体/六足/换魂组件重烘队列。
