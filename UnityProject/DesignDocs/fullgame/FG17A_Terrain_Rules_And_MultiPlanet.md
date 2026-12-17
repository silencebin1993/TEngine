# FG17A 世界生成商业化规则与多星球演进规范（GenV6）

> 需求前缀：`FGR-GEN`；测试前缀：`FGT-GEN`。
> 状态：Accepted（2026-12-17，基于多专家协同设计与红队审校定稿）。
> 上级权威：[ProjectA_GDD.md](../ProjectA_GDD.md)、[FG17 世界生成](FG17_World_Generation.md)、[FG18 海与空](FG18_Sea_And_Air.md)、[FG19 涌现通道](FG19_Emergence_Channels.md)。
> 配套架构与美术规范（仓库根相对路径）：`production/design/full-game/adr/ADR-TER-001-GenV6商业化地形与多星球架构.md`、`production/design/art-rules/25-地形美术资产与多星球视觉接入规范.md`。

---

## 1. 演进定位与版本隔离红线

现有 `WorldGenVersion v1~v5`（`WorldGenMath.cs` 单频值噪声优先级瀑布 + 正圆领地 + 直线胶囊河道 + 硬圆盘平整）已满足早期玩法原型验证，但存在无大尺度骨架、生态同质、易出窄缝碎斑、缺乏海陆/高差/掩体战术空间、多星球宽表膨胀等商业化短板。

- **版本切分红线**：
  1. **`v1~v5` 永久冻结**：严禁修改 `fg.TbWorldGenVersion` 中 `v1..v5` 行与对应 `WorldGenMath` 逻辑，确保既有存档与回归测试哈希逐字节不变。
  2. **新体系自 `WorldGenVersion >= 6`（简称 GenV6）切入**：全面升级为“Macro 图拓扑 + Meso 生态语法与战术竞技场 + Micro 形态学校验修复”的三级数据驱动管线。
  3. **`grid.chunk_size = 32` 永久冻结**：保持 1 格 = 1.0 米、Chunk = `32×32` 格、完全离线单机、确定性与区块访问顺序无关（`FGR-GEN-002`）、世界随机流与玩法随机流彻底隔离（`FGR-GEN-003`）。

---

## 2. 玩法空间标尺（规则设计的物理与战术地基）

| 约束维度 | 项目实测与权威依据 | 对地形生成规则的硬约束 |
|---|---|---|
| **车体尺度与净宽** | `fg.TbChassis.simRadius`：`air 0.70m`、`wheel 0.75m`、`hover 0.85m`、`track/burrow 0.90m`、`legged 0.95m`、`hull 1.10m`、`colossus 1.15m`（直径 2.30m）、`fixed 1.20m` | 非死胡同可通行窄口净宽 **≥ 4 格**（≥ 1.75× 巨像直径）；主干道/远征走廊/浅滩/堤道净宽 **≥ 6~8 格**；船体航道宽 **≥ 5 格** |
| **8 类别寻路分层** | `NavConst`（`ushort`）：`Player / Hostile / Amphibious / Climb / Naval` + `BlockAll` + `IsAir` | 区分 `cliff(6, BlockAll)` 与 `low_cliff(14, Climb+Air)`（供六足翻越侧袭，禁翻首领外墙）；区分 `water(1)` / `deep_water(11, Naval+Air)` / `coast(12, 陆+两栖+船通，可建船坞)` |
| **高差与掩体博弈** | 直射受墙与半高掩体阻挡，曲射可越过低掩体，飞行无视地面 | 交火区配置 `Plateau1(+2m)` + `ramp(15)` 坡道 + `cover_wall(17)` 半高掩体簇；掩体簇净距 **≥ 4 格**，不堵死主射界 |
| **家园与生产占地** | 核心 5×5 + `core_reserve_ring=3`；装配站 5×5、仓库 5×3、回收站 4×4、矿/泵 2×2；`D-11` 禁完美迷宫 | 起始五级保障含 R200 船坞岸线通外海；矿脉与废墟按 `2×2` / `4×4` 整块成簇；敌方据点距核心 ≥ 64 格、距手工锚点外缘 ≥ 60 格 |
| **FG19 涌现通道 11** | `ter.obstacle(1101)`、`ter.water(1102)`、`ter.cover(1103)`、`ter.ground(1104)`；`pit_max=8`、`bridge_max=8`、`marks_max=64` | 主战区混入可熔 `ruin(5)` 与水域（供船体 2.5× 泵水直冷、冰桥与熔坑反应）；核心保护环、室内入口保护区与唯一主干浅滩禁止永久破坏软锁 |

---

## 3. `fg.TbGridTerrain` 统一编码矩阵（0..10 冻结 + 11..18 追加）

> `0..10` 为已上线基础格与 FG19 战痕码（只读冻结）；`11..18` 为 GenV6/FG18/战术地形追加码；`19..31` 预留给未来异星专属地面语义。

| Code | ID | 中文名 | `buildable` | `navCost` | 8 类 `NavGrid` 通行权限 | `meltable` | `destructible` | 玩法与合规说明 |
|---|---|---|---|---|---|---|---|---|
| **0..10** | *(冻结)* | `buildable`~`meltpit` | *(按既有表)* | *(按既有表)* | *(按既有表)* | 仅 `5=ruin` 为 1 | 0 | 保持 `fgdata_grid.py` 原定义与回归哈希不变 |
| **11** | `deep_water` | 外海深水 | **0** | `0`（阻） | 仅 `Naval(1)` + `Air` | **0** | **0** | 外海深水；禁普通建造，海上平台走深水锚点（`FGR-SEA-013`） |
| **12** | `coast` | 海岸浅滩 | **1** | `1` | `Player/Hostile/Amphibious/Climb/Naval(1)` + `Air` | **0** | **0** | `buildable=1` 满足 `check_luban R12` 建船坞（`requiredTerrain="coast"`） |
| **13** | `acid_marsh` | 酸沼湿地 | **0** | `3` | 全陆/两栖/船可通（代价 3，附腐蚀）+ `Air` | **0** | **0** | 对齐 FG18 §2 不可建；高代价引导寻路优先绕行 |
| **14** | `low_cliff` | 低崖断层 | **0** | `0`（阻） | 仅 `Climb(2)` 六足 + `Air` | **0** | **0** | 区别于 `cliff(6)` `BlockAll`；供六足侧翼翻越与半遮挡，禁翻首领外墙 |
| **15** | `ramp` | 台地缓坡 | **0** | `1` | `Player/Hostile/Amphibious/Climb(1)` + `Air`；禁 `Naval` | **0** | **0** | 连接相邻台地缓坡；`buildable=0` 防传送带/建筑悬空 |
| **16** | `road` | 工业主干道 | **1** | `1` | 全陆/两栖/攀爬(1) + `Air`；禁 `Naval` | **0** | **0** | 净宽 ≥ 6 格；`buildable=1` 许架电塔/跨路带；`meltable=0` 守 I-07 |
| **17** | `cover_wall` | 半高掩体 | **0** | `0`（阻） | 仅 `Climb(2)` 可翻 + `Air`；阻直射、许曲射 | **0** | **1** | FG19 `ter.cover`/`ter.obstacle`；可拆/可攻城击毁，毁后经 `d1:` 归 `0` |
| **18** | `ice_bridge` | 冻结冰桥 | **0** | `1` | 全陆/两栖/攀爬(1) + `Air`；阻 `Naval` | **0** | **1** | FG19 冻结桥（上限 8）；禁建建筑，履带/六足踏碎或明火融化归 `1` |

### `ramp(15)` 坡面高度唯一解码纯函数
单 Chunk 派生语义 `ChunkSemanticCell.HeightTierAndRelief`（1B）高 3 位为阶层 $T \in [0..7]$，低 5 位为 $r \in [0..31]$。当 `TerrainCode == 15 (ramp)` 时，高 3 位记录**低端基准阶层** $T_{\text{low}}$，低 5 位线性编码 $T_{\text{low}} \to T_{\text{low}}+1$ 之间的坡面归一化高度：
$$H = H(T_{\text{low}}) + \frac{r + 0.5}{32.0} \cdot \Delta H_{\text{tier}}$$
标准阶差 $\Delta H_{\text{tier}} = 2.0\text{ m}$ 时精度为 **6.25 cm**。网格构建（`JobBuildTerrainMeshV6`）与逻辑拾取（`Main/Sim/TerrainRaycast` DDA）必须调用同一纯函数解码。

---

## 4. 三级分层生成管线（Macro → Meso → Micro）

借鉴《死亡细胞》先解图拓扑再落空间模板的“骨架不崩”法则，以及《泰拉瑞亚》多 Pass 流水线与保护掩码的“生态有序且无坏图”法则：

### 4.1 宏观层 Macro（`WorldPlanV6`，全 16.16 定点整数，预算 ≤ 8 ms，不入档）
1. **Pass M1 外海扇区与大陆基盘（FG18）**：按子种子划分 1 个外海扇区（扇区角 `75°~105°`，海岸弧距核心 `300~600` 格），划分陆域与 `OceanShelf`；白潮预留区优先贴合海岸（`FGR-SEA-002`）。
2. **Pass M2 阵营领地与生态翘曲 Voronoi（含 `FGR-GEN-041` 防剧透）**：
   - 保持四阵营彼此夹角 ≥ 60°、互不重叠、不入家园 R200 保护区；用 **Domain-Warped Voronoi（定点坐标翘曲距离场）** 替换硬正圆，生成有机过渡边界的 `BiomeId`（地球 0..7）与外圈软门槛危害带（澄净 100 格酸沼、超频 100 格高温辐射带）。
   - **白潮防剧透铁律（`FGR-GEN-041`）**：`WorldPlan` 仅保留白潮预留区空间不与其他领地重叠；**生成期 Chunk 采样严禁输出 `BiomeId = 5`**，第三幕着陆揭示前该区域按普通 `WastelandFringe(6) / OceanShelf(7) / coast(12)` 生成与渲染；仅在第三幕着陆事件后由 `BeachheadService` 写入运行时 `BiomeOverrideZone` 激活。
3. **Pass M3 流域水系与湖泊拓扑**：生成 2~4 条带中点位移与曲率扰动的自然河道（宽 5~12 格，从分水岭流向外海）；保证核心 R200 内至少有 1 段可建船坞的岸线且水路连通外海；沉淀湖生成不规则湖盆（`water` 湖心 + `acid_marsh` 环带 + 低污染陆路堤道）。
4. **Pass M4 战略主干道网（骨架图）**：以归还核心为根，对四阵营入口、室内入口（`relay_hall_gate` / `data_center_gate`）、洗礼塔堤道、白潮预留区与船坞点构建 **MST 最小生成树 + 1~2 条战略环线**；展开为宽 **6~8 格**的最高优先级保护走廊，遇河自动在交点雕刻宽 ≥ 6 格浅滩（`Ford`）或预留桥位，结构性保障 100% 陆路可达。
5. **Pass M5 手工锚点模板与五级起始保证**：放置全部 `PlannedLandmarkSlot`（含破碎都市/铸造前哨、首领场地、室内入口、海上锚点）；升级 `StartZoneGuarantee` 补齐第 5 级 R200 船坞岸线校验。
6. **Pass M6 Chunk 级 CSR 空间桶索引**：将全部 Macro Zone 按 `4×4 Chunk`（128×128m）桶建 CSR 索引，使每个 Chunk Job 仅遍历命中的 **0~8 个局部 Zone**，彻底消除全图线性扫描。

### 4.2 中观层 Meso（单个 Burst `IJob` 在 `36×36` Halo 临时内存内执行，目标 ≤ 1.0 ms）
1. **Pass S1 多八度 FBM + Ridged 山脊高程场**：3-Octave 定点 FBM + Ridged 噪声取代单频噪点，形成连续山脉、台地与盆地阶层。
2. **Pass S2 生态地貌语法（Biome-Specific Grammar）**：按 `BiomeId` 切换中观结构，杜绝“换色同质”：
   - `0=ReturnValley`（归还谷地）：平缓开阔（可建 ≥ 72%）、成簇矿脉与规整废墟；
   - `1=ShatteredCity`（破碎都市）：旋转正交街区（6~8 格主街 + 4 格支巷）+ 高比例可熔 `ruin(5)` + 成排 `cover_wall(17)`；
   - `2=FoundryOutpost`（铸造前哨）：工业梯田台地（`Plateau1` + 规则 `ramp(15)`）+ 金属矿带 + 宽阔炮阵射界；
   - `3=SedimentLake`（沉淀湖）：浅水岛链 + `acid_marsh(13)` 沼泽边缘 + 水陆多向包抄通道；
   - `4=HeatDeathDatacity`（热寂数据城）：散热沟槽 + `low_cliff(14)` 攀爬断层 + 冷却水池。
3. **Pass S3 战术竞技场与三线空间（Arena–Corridor–Flank）**：主干道压平写入 `road(16)`；据点/POI 竞技场（R=14~22 格）保底雕刻 **≥ 2 个宽 ≥ 6 格入口**，中环布置 3~5 组长 3~4 格 `cover_wall(17)` 掩体簇（簇间净距 ≥ 4 格）与 1~2 块可熔 `ruin(5)`；大型台地自动雕出宽 4~6 格 `ramp(15)` 坡道。
4. **Pass S4 锚点模板融合**：保护核内严格遵守手工模板（首领外墙标 `BlockAll` 防六足逃课），过渡带径向加噪混合周边生态。

### 4.3 微观层 Micro（同一 Burst Job 收尾输出 `32×32` 逻辑块 + `34×34` 控制图数据）
1. **Pass U1 形态学去噪与卡车缝清理**：基于 `36×36` Halo 执行 3×3 整数形态学滤波——抹除 1~2 格孤立碎崖/水点；对宽度 ≤ 3 格且两侧连通的“卡车微缝”自动拓宽至 ≥ 4 格或合并封死；消除对角棋盘格（Diagonal Pinch）假通道。
2. **Pass U2 水深分级、岸线与 `EdgeMask4`**：陆水交界 1~2 格生成 `coast(12)`，远岸深水域分级为 `deep_water(11)`，计算 4 邻边掩码（0..15）与过渡权重。
3. **Pass U3 资源成簇与散点避让**：矿脉/油井/废墟按核心簇生成，确保满足 `2×2`/`4×4` 采集建造；主干道、竞技场中心、锚点核与起始保护区打上 `MainCorridor` / `LandmarkFootprint` / `NoPropScatter` 掩码供表现层散点严格避让。

---

## 5. 十大可玩性硬不变量与四级修复闭环

### 5.1 商业化硬不变量矩阵（CI 50 种子集 100% 门禁）
| ID | 作用域 | 不可妥协的可玩性红线 | 校验方式 |
|---|---|---|---|
| **I-01** | Macro | 归还核心 ↔ 四阵营主入口 / 室内入口 / 洗礼塔 / 白潮预留区 **100% 陆路（`ClassPlayer`）可达** | 主干道骨架 + `NavKernel` 分层校验（`FGT-GEN-004`） |
| **I-02** | Macro/Chunk | 主干道/浅滩/堤道净宽 **≥ 6 格**；非死胡同可通行窄口净宽 **≥ 4 格** | Zone 半宽断言 + Chunk 形态学修复 |
| **I-03** | StartZone | 五级保证：R12 无崖低污；R24 平地+水/金属(≥2×2)+废墟(≥4×4)；R64 无据点+稀土(≥2×2)；R128 油井(≥2×2)；R200 船坞岸线直通外海 | `JobAnalyzeStartV6` + 水系连通图校验 |
| **I-04** | Macro | 四阵营夹角 ≥ 60°、含危害带互不重叠、不入 R200 家园；锚点间距 ≥ `minGap`；据点距锚点外缘 ≥ 60 格 | `WorldPlan` 整数几何断言 |
| **I-05** | Meso | 竞技场 ≥ 2 个宽 ≥ 6 格入口；掩体簇净距 ≥ 4 格不封死射界；出生/撤离点 R6 零障碍零危害 | 竞技场构造断言 + 掩体间距检查 |
| **I-06** | Chunk/Nav | `cliff(6)` 与首领外墙 = `BlockAll`；`low_cliff(14)` 仅 `Climb+Air`；`deep_water(11)` 仅 `Naval+Air`；`coast(12)` 陆/两栖/船全通 | `TbGridTerrain` 掩码审计 + `NavGrid` 单测 |
| **I-07** | Runtime/FG19 | 熔坑/焦土/冰桥严禁覆盖核心保护环、室内入口保护区或唯一主干浅滩/桥位；超限（8/8/64）安全拦截 | 战斗内核门禁 + `SemanticFlags` 掩码校验 |
| **I-08** | Chunk | 禁止 1~2 格孤立碎崖/碎水；禁止不可达的 <16 格陆地孤岛与对角假通路 | `36×36` Halo 形态学滤波 |
| **I-09** | Global | 100% 整数/16.16 定点，跨平台/Burst/托管/任意区块访问顺序逐字节一致 | 回归哈希 + 乱序/战斗扰动双自检（`FGT-GEN-001/002`） |
| **I-10** | Save/Version | 新管线从 `v6` 起步，`v1~v5` 零修改；`d1:` 差异存档完全兼容 | 50 种子 CI + 3 种子旅程机器人 + 旧档哈希守护 |

### 5.2 四级确定性修复与兜底闭环（绝对终止，严禁死循环）
1. **L0 预防式构造**：保护掩码优先级压制噪声，95%+ 种子一次合法。
2. **L1 局部雕刻修复（< 0.2ms）**：Chunk 内 3×3 形态学就地清理窄缝；若锚点连通被堵，沿“锚点入口 → 最近主干道节点”注入宽 6 格的确定性 `FlattenCorridor` Zone，不改变锚点选址。
3. **L2 单项派生子种子局部重随（$K_{\max} \le 16$）**：某领地/锚点/起始保证项违规时，仅以 `Hash(WorldSeed, SurfaceSalt, PassId, ItemIdx, attempt)` 重算**该失败项**，绝不重随整张世界。
4. **L3 确定性几何兜底（必终止、必记日志）**：穷尽 $K_{\max}$ 后执行极坐标步进强制 `Stamp` + 6 格强制浅滩/堤道雕刻，并将退化记录写入 `WorldPlan.Failures`（保证局内可玩不软锁，CI 测试集直接报红提醒策划调表）。

---

## 6. 全动态 Luban 数据驱动表族（支撑多星球零代码扩展）

彻底取代 `fg.TbWorldGenVersion` 的 50+ 列单星膨胀宽表，新增 6 张权威 Luban 表（进入星球时一次性编译为 `NativeArray` 喂给 `Main/Sim` Burst 内核）：

| 表名 | 职责定位 | 关键字段摘要 |
|---|---|---|
| **`fg.TbPlanet`** | 星球总控表（`fg.TbSurface` 追加 `planetId` 关联） | `planetId`, `pipelineId`, `genVersion`, `biomeSet`, `territorySet`, `guaranteeSet`, `constraintSet`, `oceanSectorMinDeg/MaxDeg`, `seaLevelQ8`, `gravityQ16`, `hazardDomain`, `artPackAddress`, `yooTag` |
| **`fg.TbBiome`** | 生态中观地貌规则（单星 ≤ 16 个 `BiomeId`） | `biomeSet`, `biomeId(0..15)`, `biomeKey`, `heightBaseQ8`, `heightAmpQ8`, `terraceStepQ8`, `macroFreqQ`, `mesoFreqQ`, `cliffRatio`, `lowCliffRatio`, `waterRatio`, `ruinMeltableRatio`, `coverClusterDensity`, `arenaTemplateId`, `roadStyle`, `hazardWeight`, `runtimeActivationOnly` |
| **`fg.TbGenPipeline`** | 星球生成管线目录 | `pipelineId`, `genVersion`, `description`, `hashSalt` |
| **`fg.TbGenPass`** | 可插拔 Pass 流水线（数据配置顺序与开关） | `pipelineId`, `order`, `stage(Macro/Meso/Micro)`, `passOp(固定AOT算子枚举)`, `enabled`, `writeProtectMask`, `salt`, `p0..p5`(6 个定点参数槽) |
| **`fg.TbGenConstraint`** | 声明式校验与修复规则表 | `constraintSet`, `ruleId`, `scope`, `checkOp(MinWidth/Reachable/StartGuarantee/AngleMin/NoOverlap/WaterToOcean)`, `targetCode`, `minValue`, `repairTier`, `maxAttempts`, `severity` |
| **`fg.TbPlanetTerrainPalette`** | 星球逻辑码→表现切片/白盒兜底色映射 | `planetId`, `biomeId`, `terrainCode`, `primarySlice`, `secondarySlice`, `whiteboxHex`, `tintBias`, `roughnessBias` |
