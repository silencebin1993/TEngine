# 美术概念图重出与 3D 重烘队列（Task 5.2）

> 依据 `production/design/art-rules/16-挂点与拆件规格.md`、`specs/no-nose-socket-topology/spec.md` 与 `AGENTS.md`（美术生成由用户自控，不自动消耗生图额度或跑显卡重烘）。
> 全部 3D 管线唯一根：`TEngine/UnityProject/Assets/GameRes/Art/Production~/{hub,mech-pipeline}`。

---

## 一、总控清点（受影响资产清单）

### Batch A：4 款核心变更车体（无车头外挂 · 标准 4 处挂点）

| 内部 ID | 新显示名 | 3D 资产根前缀 | 核心造型与挂点变更要点 |
| :--- | :--- | :--- | :--- |
| `chassis_hull` | 船体 | `mch_player_ship_base` (`p_hull`) | **废除开口登陆跳板门**；重塑为封闭式锐利破浪楔形舰首（内嵌青蓝能源核导光窗），中前 M 级转塔座，两舷 `skt_mod_l/_r` 与水线以上 `skt_func_l/_r` 导轨，宽阔 `skt_mod_top` 平台与尾部双涵道喷水口 |
| `chassis_legged` | 六足 | `mch_player_legged_base` (`p_body`) | **纯机械六足无轮**（彻底移除腿端车轮与空轮叉）；三对六足放射对称外展，侧挂 `skt_mod_l/_r` 与侧裙 `skt_func_l/_r` 上移至背甲左右斜肩避开中腿髋关节 |
| `chassis_colossus` | 巨像 | `mch_player_colossus_base` (`p_hull`) | 重装双/四履带高甲厚重车体，车尾配重型液压驻锄结构件（`BraceDeploy`），前段封闭装甲坡面内嵌能源核导光窗，严格无前挂 |
| `chassis_burrow` | 掘进 | `mch_player_burrow_base` (`p_hull`) | 前段半封闭机械钻头结构件内嵌于车首主甲（非可拆外挂），低矮流线潜地楔形背甲，顶面标准 M 级法兰转塔座与成对侧挂/侧裙 |

### Batch B：8+1 换魂顶置主武器（全部装于 `skt_weapon` 360° 法兰，低区半径 `≤0.38m`）

| 内部 ID | 新显示名 | 挂点规格 | 换魂顶置形态要点（含互斥约束） |
| :--- | :--- | :--- | :--- |
| `comp_shovel` | 斥力震波炮 | `skt_weapon` (M) | 重型双轨电容聚能声波发射器，前开口矩形相位发射阵面，带 4 颗螺栓圆环标准 M 法兰；**严禁出现推铲/推土刀片或车头拖挂结构** |
| `comp_orbit` | 磁浮飞刃阵 | `skt_weapon` (M) | 中央电磁悬浮发生环 + 环形悬停轨道槽，环内悬浮多枚高频合金飞刃模块；低矮盘状主轮廓配标准圆环底座 |
| `comp_worm_drill` | 震地裂岩炮 | `skt_weapon` (M) | 垂直下砸/重型短粗榴弹式破甲震击炮塔，加厚炮盾与双液压缓冲筒；炮管根部收于低区 `0.38m` 包络内 |
| `comp_ram` | 热熔打桩臂 | `skt_weapon` (M) | 回转基座 + 紧凑折叠重型液压活塞打桩臂，前端高能红热熔切桩头；**禁止前置车身固定撞角形态** |
| `comp_claw` | 磁力撕裂臂 | `skt_weapon` (M) | 回转基座 + 双对称电磁液压钳臂与中央磁吸聚能线圈；前端双钳微张指向 `+X` |
| `comp_pulser` | 奇点内爆器 | `skt_weapon` (M) | 低矮球形强磁约束核心 + 三向环形导流环与引力透镜发射口，标准 M 法兰底座 |
| `comp_sprayer` | 燃油迫击炮 | `skt_weapon` (M) | 仰角可调短粗重型双联燃液迫击炮桶 + 侧面压力燃油罐，炮塔配重收于 `≤0.35m` 后缘 |
| `comp_sentry` | 电弧信标桩 | `skt_weapon` (M) | 顶部折臂式投放吊臂 + 待发折叠式电容信标桩弹仓，安装于标准圆环底座 |
| `comp_ring_sprinkler` | 导电水幕 | `skt_weapon` (M/S) | 360° 环形高压雾化水幕喷淋环（替换旧生化酸雾视觉，强调高纯水冷青蓝高压喷嘴与储液管路） |

### Batch C：去车头功能/结构模块（逻辑单槽 · 成对镜像或顶后单槽）

| 内部 ID | 显示名 | 新挂点 | 形态要点（无车头前挂） |
| :--- | :--- | :--- | :--- |
| `func_dash` | 相位推进器 | `skt_func_l/_r` | 左右对称侧裙式矢量相位喷口模块（带导轨卡箍），向后外侧喷射淡青相位推进焰；**废除车头撞角/中线推进器形态** |
| `func_marker` | 全息锁定吊舱 | `skt_func_l/_r` | 紧贴侧裙导轨的可伸缩光学/激光全息指示吊舱（左件 `{id}` + 右件 `{id}_mir`），垂直错开侧挂 ≥0.25m |
| `func_spikes` | 主动防御装甲裙 | `skt_func_l/_r` | 分块模块化爆炸反应装甲侧裙方块 + 尾端供块匣（`p_feeder`），严禁尖刺/有机造型 |
| `struct_armor` | 复合重甲 | `skt_mod_l/_r` | 加厚斜角多层复合装甲侧挂板（四角螺栓 + 导轨卡箍），左 `{id}` + 右 `{id}_mir` |
| `struct_armor_skirt` | 铸造偏转侧盾 | `skt_mod_l/_r` | 厚重楔形倾斜铸钢偏转护盾板，强化侧面斜角跳弹曲面 |
| `struct_fin` | 过载液冷排 | `skt_mod_l/_r` | 多片密集纵向液冷散热鳍片阵列 + 底部微型冷却液泄压阀口 |
| `struct_cargo` | 磁吸货舱 | `skt_mod_top` | 低矮模块化货柜舱（`0.50×0.60×≤0.30m`），带顶部磁吸锁扣与导轨卡箍 |
| `struct_relay` | 折叠信号中继 | `skt_mod_top` | 平台后半（`x∈[-0.25, 0]`）可向后放倒绝缘子信号桅杆，放倒高度 `≤0.30m` |

---

## 二、外部 Flow 可复制英文提示词（Batch A 与 Batch B 首批）

### 1. `chassis_hull`（船体 · 封闭破浪楔形舰首）

```text
3D industrial sci-fi amphibious hover-hull chassis only, pure mechanical warship hull without top turret, closed sharp wave-piercing wedge bow replacing any landing ramp door, embedded cyan-blue energy core light slit on front glacis slope, flat central circular turret mount ring with 4 bolts on mid-front deck, clean rectangular side mounting rails on left and right upper hull, lowered side skirt rails above waterline, flat rear cargo deck platform behind turret mount, twin shrouded waterjet thrusters at stern, matte off-white and gunmetal grey painted armor with dark charcoal mechanical frame, three-quarter high isometric top-front view facing bottom-right, solid neutral medium-grey studio background, crisp hard-surface edges, no weapon turret, no wheels, no text, no watermark
```

- **主体与结构**：封闭式锐利破浪楔形舰首（彻底废除旧版开口登陆跳板门），前斜坡内嵌青蓝能源核导光窗，中前圆环转塔座，两舷上下错开的侧挂/侧裙导轨、顶后平台与尾部双涵道喷水口。
- **互斥排除项**：严禁出现炮塔武器、车头外挂挡板、开口登陆舱门或车轮；保持单车体完整交付，方便在管线中直接挂载通用武器。

### 2. `chassis_legged`（六足 · 纯机械六足无轮背甲斜肩）

```text
3D industrial sci-fi six-legged mechanical walker chassis only, pure hexapod chassis without wheels or wheel forks, six heavy articulated mechanical legs with wide non-slip flat foot pads arranged symmetrically three per side, low-profile sloped armored carapace body, empty circular turret mounting plate with 4 bolts on top center, side module mounting rails shifted onto upper sloped shoulder armor clear of middle leg hip joints, secondary side skirt rails below shoulder edge, embedded cyan energy core viewport on front slope, matte off-white armor plates and dark gunmetal mechanical joints, three-quarter high isometric view facing bottom-right, neutral studio grey background, no weapon turret, no wheels, no text
```

- **主体与结构**：纯粹机械六足（每侧 3 足、宽大防滑平板脚），低矮背甲车体，侧挂与侧裙导轨上移至背甲左右斜肩避开中腿髋关节。
- **互斥排除项**：严禁生成任何轮子、轮毂或轮叉结构，严禁出现车头前挂凸起与顶部武器。

### 3. `chassis_colossus`（巨像 · 重装履带与尾部液压驻锄）

```text
3D industrial sci-fi super-heavy armored tracked chassis only, extra-wide twin heavy armored track pods, massive sloped composite front armor hull without any front attachment or plow, embedded cyan energy core indicator window on front glacis, reinforced circular M-tier turret ring with 4 bolts on upper deck, twin heavy hydraulic stabilizer spades folded neatly at rear hull edge, clean side armor mounting rails and side skirt rails, rear flat auxiliary platform, industrial off-white and heavy dark steel palette, three-quarter high isometric view, neutral studio grey background, no turret weapon, no front bumper spikes, no text
```

- **主体与结构**：宽体加强履带巨像底盘，重装复合斜甲车首与车尾双液压驻锄（体现 `BraceDeploy` 架炮稳固特色），保留标准顶面法兰与侧面挂轨。
- **互斥排除项**：不含顶置炮塔、不含车头推铲/撞角外挂、不破坏低矮车首轮廓。

### 4. `chassis_burrow`（掘进 · 封闭车首内嵌破土钻铲）

```text
3D industrial sci-fi subterranean tunneling armored chassis only, low-profile streamlined wedge hull with integrated shielded mechanical rotary earth-drill head recessed cleanly inside the armored front prow, heavy armored track units tucked tightly under side sponsons, empty standard circular turret mounting ring on roof deck, side rail hardpoints and rear equipment platform, embedded cyan core light bar, industrial off-white and charcoal steel finish with subtle edge wear, three-quarter high isometric view, neutral grey studio background, no top turret weapon, no external protruding bumper module, no text
```

- **主体与结构**：前段将封闭式破土机械钻头作为车首内嵌结构件融于装甲楔形轮廓内，低矮潜地背甲配标准顶部法兰和侧挂导轨。
- **互斥排除项**：不含顶置炮塔、不额外外挂前置防撞架或侧翼夸张突刺。

### 5. `comp_shovel`（斥力震波炮 · 换魂顶置主武器）

```text
3D isolated sci-fi turret weapon module only, top-mounted repulsive shockwave cannon on a standard circular M-tier mounting flange ring with 4 bolts, compact armored turret housing keeping base radius tight, wide rectangular twin-rail acoustic force projector emitter array on front face with glowing pale-cyan capacitor coils, subtle gunmetal frame and matte off-white armor shroud, clean flat underside of mounting flange at origin, three-quarter high isometric view facing bottom-right, neutral studio grey background, no vehicle chassis, no bulldozer blade, no tracks, no wheels, no text
```

- **主体与结构**：标准 M 级圆环法兰底座上的紧凑重型斥力震波炮塔（矩形双轨电容聚能声波发射阵面），严格压低底座外径满足 `≤0.38m` 低区回转净空。
- **互斥排除项**：严禁出现推铲/推土刀片外观，严禁出现底盘车身、履带或轮子。

### 6. `comp_orbit`（磁浮飞刃阵 · 换魂顶置主武器）

```text
3D isolated sci-fi turret weapon module only, top-mounted magnetic levitation blade array emitter on a standard circular M-tier flange base with 4 bolts, low-profile circular electromagnetic accelerator ring housing with glowing cool-cyan field coils, four sharp geometric alloy hovering blades suspended evenly around the outer magnetic track ring, matte off-white and gunmetal industrial finish, three-quarter high isometric view, neutral studio grey background, no vehicle chassis, no organic shapes, no text
```

- **主体与结构**：标准圆环底座 + 扁平环状电磁加速发生环 + 外圈均匀悬浮的硬表面几何合金飞刃。
- **互斥排除项**：严禁包含底盘、车轮或履带，飞刃保持简洁机械几何切片而非玄幻法器。

### 7. `func_dash`（相位推进器 · 成对侧裙单侧件）

```text
3D isolated sci-fi vehicle side-skirt functional module only, compact lateral phase-thruster pod designed for vehicle side rail mounting, standardized square steel mounting rail with twin end clamps and 4 corner bolts on inner backplate, angled twin vectored micro-nozzles pointing rearward and slightly outward with subtle cool-cyan phase vent glow, matte dark gunmetal frame and charcoal armor shroud, three-quarter isometric view, neutral grey studio background, no vehicle chassis, no front bumper ram, no spikes, no text
```

- **主体与结构**：`skt_func_l` 左侧裙专用相位推进喷口单件（带标准导轨与卡箍、斜向后方微喷口），右侧直接由管线/Unity 生成 `_mir` 真镜像。
- **互斥排除项**：严禁出现车头撞角/铲头、尖刺或完整底盘。

---

## 三、执行方式（人工/外部触发命令参考）

待用户在 Flow 审核挑图并放入 `Art/Production~/hub/` 后，可在本机无头并发重烘与预检（不消耗大模型 Token）：

```powershell
# 示例：批量并发运行 Stage 4~5 无头重烘（先校验配方，再视需求启动）
python f:\Project\BinGames\TEngine\UnityProject\Assets\GameRes\Art\Production~\tools\art_pipeline\pipeline.py --check
```
