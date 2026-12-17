using System.Collections.Generic;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Content;
using TEngine;
using UnityEngine;

namespace GameLogic.View
{
    /// <summary>
    /// FG1-VFX-01 机身形变部件库（FGR-FW-020、022；美术规则 02 §3、05 §4）——占位低模，程序生成，**正式美术到位前的占位**（B22，DEBT-FG2VFX02-01；FG2-VFX-02 扩到名表 16 个，DEBT-EMG4E2E01-02 补齐至全量 25 个作战组件）。
    ///
    /// ── 结构 ──
    /// 每类状态（形变态 / 喷口态 / 线圈态）一个独立挂点组，组里两类部件：
    /// - 底盘件：与组件无关的整机轮廓变化（形变态＝两侧散热鳍扇形展开；喷口态＝尾部两具喷口 + 两侧外露管线；线圈态＝环绕机身的电磁线圈环）；
    /// - 组件件：每个作战组件在这一类状态下自己的变化（连射器炮管发红 / 重炮长管发红 / 冲刺器撞角发红 / 标记器天线升起 / 旋刃环刀片外伸 / 拆解钳钳颚张开 / 阵营标志与旧时代独特组件……共 25 组件 × 3 状态）。
    /// 每个部件又分“实体”（金属，Standard）与“发光”（自发光色，无光照）两件，上帝视角下靠轮廓变化 + 自发光辨认（FGR-FW-022）。
    ///
    /// ── 实例化（FGR-FW-022 / FG02 第 7 章）──
    /// 每个部件 = **一个 GameObject、一个 MeshFilter、一张网格、一份材质**（外形槽只取第一个 MeshFilter 的已知坑不会踩：每件本来就只有一个）。
    /// 网格按（组件, 类别, 件）缓存、所有机器共用同一个 Mesh 实例；材质按（类别, 件）共用、全部开 GPU Instancing——同屏 N 台机器的同一部件
    /// 由引擎合批为实例化绘制，不给每台机器生成独立网格或材质。数量上限：网格 ≤ 3 类 × (1 底盘 + 25 组件) × 2 件 + 1 信号光柱 = 157，材质 = 1 实体 + 3 发光（光柱共用线圈态的青蓝发光材质）。
    ///
    /// ── 坐标 ──
    /// 部件挂在机器命中盒（胶囊，中心在原点、高 2、半径 0.5）下面，与 <see cref="PlaceholderSilhouette"/> 同一局部坐标：+Z 朝前、地面 y = -1。
    /// 三角面数：每个组件的一套状态（底盘件 + 组件件）≤ 1,000（美术规则 02 §2 作战组件预算，自检核对）。
    /// </summary>
    public static class MachineMorphLibrary
    {
        public enum PartRole : byte
        {
            Solid = 0,
            Glow = 1,

            /// <summary>接入信号光柱（美术规则 05 §4“接入口射出一道青蓝色信号光柱”）：只有底盘件的形变态有，只在信号真的接在这台机器上时显示
            /// （AI 自带限制器类固件常驻形变态时不显示，免得像是被接入了——FGR-BASE-020）。材质与线圈态发光共用同一份青蓝材质。</summary>
            Signal = 2,
        }

        /// <summary>信号光柱部件的节点名（<see cref="MachineMorphView"/> 按它找到光柱、随接入状态开关）。</summary>
        public static readonly string SignalBeamName = ChassisKey + "." + PartRole.Signal + MachineMorphView.PlaceholderTag;

        /// <summary>底盘件的“组件键”（与任何作战组件无关）。</summary>
        public const string ChassisKey = "chassis";

        /// <summary>每个组件一套状态（底盘件 + 组件件）的三角面上限（美术规则 02 §2：作战组件 ≤ 1,000）。</summary>
        public const int TriangleBudgetPerState = 1000;

        public static readonly Color SolidColor = new Color(0.86f, 0.89f, 0.92f, 1f);   // 玩家机队冷白装甲（美术规则 03）
        public static readonly Color LimiterGlow = new Color(1f, 0.28f, 0.1f, 1f);      // 枪管发红：红热
        public static readonly Color FluidGlow = new Color(1f, 0.62f, 0.12f, 1f);        // 喷口内壁橙红热光
        public static readonly Color EmGlow = new Color(0.25f, 0.92f, 1f, 1f);           // 线圈青蓝光环

        private const string GlowShader = "BinGames/SimInstancedUnlit";
        private static string SolidShader => BinGames.Presentation.PresentationMaterials.ShaderName(BinGames.Presentation.PresentationMaterialUse.Lit); // PL-RP-02：随管线（Built-in = Standard / URP = URP Lit）

        private static readonly Dictionary<(string Comp, MorphMask Cat, PartRole Role), Mesh> Meshes = new Dictionary<(string, MorphMask, PartRole), Mesh>();
        private static readonly HashSet<(string, MorphMask, PartRole)> Empty = new HashSet<(string, MorphMask, PartRole)>();
        private static Material _solid;
        private static readonly Material[] GlowMaterials = new Material[3];

        /// <summary>当前缓存的网格份数（自检：机器数翻倍时不变）。</summary>
        public static int MeshCount => Meshes.Count;

        public static int MaterialCount
        {
            get
            {
                int n = _solid != null ? 1 : 0;
                foreach (Material m in GlowMaterials)
                {
                    n += m != null ? 1 : 0;
                }
                return n;
            }
        }

        public static Color GlowColor(MorphMask category) => category switch
        {
            MorphMask.Limiter => LimiterGlow,
            MorphMask.Fluid => FluidGlow,
            _ => EmGlow,
        };

        /// <summary>（组件, 类别, 件）的共享网格；这一件没有几何（例如某组件在某类状态下只有发光件）时返回 null。</summary>
        public static Mesh MeshFor(string componentKey, MorphMask category, PartRole role)
        {
            var key = (componentKey ?? ChassisKey, category, role);
            if (Meshes.TryGetValue(key, out Mesh cached) && cached != null)
            {
                return cached;
            }
            if (Empty.Contains(key))
            {
                return null;
            }
            var b = new Builder();
            Build(b, key.Item1, category, role);
            if (b.VertexCount == 0)
            {
                Empty.Add(key);
                return null;
            }
            Mesh mesh = b.ToMesh($"morph_{key.Item1}_{MachineMorph.Describe(category)}_{role}".ToLowerInvariant());
            Meshes[key] = mesh;
            return mesh;
        }

        /// <summary>这一类状态、这一件的共享材质（GPU Instancing 已开）。</summary>
        public static Material MaterialFor(MorphMask category, PartRole role)
        {
            if (role == PartRole.Signal)
            {
                return MaterialFor(MorphMask.Electromagnetic, PartRole.Glow); // 信号光柱与线圈光环同为青蓝（信号色），共用一份材质
            }
            if (role == PartRole.Solid)
            {
                if (_solid == null)
                {
                    _solid = NewMaterial(SolidShader, SolidColor, "MorphSolid");
                }
                return _solid;
            }
            int i = MachineMorph.IndexOf(category);
            if (i < 0)
            {
                return null;
            }
            if (GlowMaterials[i] == null)
            {
                GlowMaterials[i] = NewMaterial(GlowShader, GlowColor(category), "MorphGlow_" + MachineMorph.Describe(category));
            }
            return GlowMaterials[i];
        }

        /// <summary>某组件一套状态（底盘件 + 组件件，实体 + 发光 + 形变态的信号光柱）的三角面数。</summary>
        public static int StateTriangles(string componentId, MorphMask category)
        {
            int n = 0;
            foreach (string key in new[] { ChassisKey, componentId })
            {
                foreach (PartRole role in new[] { PartRole.Solid, PartRole.Glow, PartRole.Signal })
                {
                    Mesh m = MeshFor(key, category, role);
                    n += m != null ? m.triangles.Length / 3 : 0;
                }
            }
            return n;
        }

        /// <summary>释放全部网格与材质（整个世界卸载时，各地点的表现对象此时已销毁）。</summary>
        public static void ReleaseAll()
        {
            foreach (Mesh m in Meshes.Values)
            {
                if (m != null)
                {
                    UnityObjects.Release(m);
                }
            }
            Meshes.Clear();
            Empty.Clear();
            if (_solid != null)
            {
                UnityObjects.Release(_solid);
            }
            _solid = null;
            for (int i = 0; i < GlowMaterials.Length; i++)
            {
                if (GlowMaterials[i] != null)
                {
                    UnityObjects.Release(GlowMaterials[i]);
                }
                GlowMaterials[i] = null;
            }
        }

        private static Material NewMaterial(string shaderName, Color color, string name)
        {
            Shader shader = Shader.Find(shaderName);
            if (shader == null)
            {
                Log.Error($"[MachineMorphLibrary] 找不到着色器 {shaderName}，形变部件改用 {SolidShader}。");
                shader = BinGames.Presentation.PresentationMaterials.FindShader(BinGames.Presentation.PresentationMaterialUse.Lit); // PL-RP-02：Lit 也缺时 FindShader 再退到常驻包含的 shader
            }
            var m = new Material(shader)
            {
                name = name,
                color = color,
                enableInstancing = true,
                hideFlags = HideFlags.DontSave,
            };
            return m;
        }

        // ── 几何 ────────────────────────────────────────────────────────────────────

        private const float BodyHalfX = 0.75f;   // 占位剪影车体半宽（PlaceholderSilhouette：1.5 × 1.8）
        private const float BodyHalfZ = 0.9f;
        private const float BodyTopY = -0.37f;

        private static void Build(Builder b, string key, MorphMask cat, PartRole role)
        {
            if (role == PartRole.Signal)
            {
                if (key == ChassisKey && cat == MorphMask.Limiter)
                {
                    BuildSignalBeam(b);
                }
                return;
            }
            bool solid = role == PartRole.Solid;
            if (key == ChassisKey)
            {
                BuildChassis(b, cat, solid);
                return;
            }
            switch (key)
            {
                case ComponentCatalog.CompGunId: BuildGun(b, cat, solid); break;
                case ComponentCatalog.CompBeamId: BuildBeam(b, cat, solid); break;
                case ComponentCatalog.CompRepairBeamId: BuildRepair(b, cat, solid); break;
                case ComponentCatalog.CompCannonId: BuildCannon(b, cat, solid); break;
                case ComponentCatalog.FuncDashId: BuildDash(b, cat, solid); break;
                case ComponentCatalog.FuncMarkerId: BuildMarker(b, cat, solid); break;
                case ComponentCatalog.CompRamId: BuildRam(b, cat, solid); break;
                case ComponentCatalog.CompShovelId: BuildShovel(b, cat, solid); break;
                case ComponentCatalog.CompDroneBayId: BuildDroneBay(b, cat, solid); break;
                case ComponentCatalog.CompCoronaId: BuildCorona(b, cat, solid); break;
                case ComponentCatalog.CompSprayerId: BuildSprayer(b, cat, solid); break;
                case ComponentCatalog.CompOrbitId: BuildOrbit(b, cat, solid); break;
                case ComponentCatalog.CompSentryId: BuildSentry(b, cat, solid); break;
                case ComponentCatalog.CompPulserId: BuildPulser(b, cat, solid); break;
                case ComponentCatalog.CompClawId: BuildClaw(b, cat, solid); break;
                case ComponentCatalog.FuncSpikesId: BuildSpikes(b, cat, solid); break;
                case MachineMorph.CompJammerId: BuildJammer(b, cat, solid); break;
                case MachineMorph.CompBraceMortarId: BuildBraceMortar(b, cat, solid); break;
                case MachineMorph.CompSprayArmId: BuildSprayArm(b, cat, solid); break;
                case MachineMorph.CompRingSprinklerId: BuildRingSprinkler(b, cat, solid); break;
                case MachineMorph.CompHeatRepeaterId: BuildHeatRepeater(b, cat, solid); break;
                case MachineMorph.CompWormDrillId: BuildWormDrill(b, cat, solid); break;
                case MachineMorph.CompHeritageHowitzerId: BuildHeritageHowitzer(b, cat, solid); break;
                case MachineMorph.CompHeritageRailgunId: BuildHeritageRailgun(b, cat, solid); break;
                case MachineMorph.CompHeritageDomeId: BuildHeritageDome(b, cat, solid); break;
            }
        }

        /// <summary>整机轮廓：形变态向两侧加宽，喷口态向后加长，线圈态加一圈环——三类占不同方位，叠加时互不遮挡。</summary>
        private static void BuildChassis(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    // 两侧各 3 片散热鳍 / 外壳板，从车体侧后方向外扇形打开、平摊着（俯视看得到整片面积，车宽从 1.5 米变成约 3.4 米）。
                    // 三片高度错开几厘米，重叠处不闪面。
                    foreach (float side in new[] { -1f, 1f })
                    {
                        var pivot = new Vector3(side * (BodyHalfX - 0.05f), -0.5f, -0.2f);
                        float[] degs = { 45f, 70f, 95f };
                        for (int k = 0; k < degs.Length; k++)
                        {
                            float a = degs[k] * Mathf.Deg2Rad;
                            var dir = new Vector3(side * Mathf.Sin(a), 0f, -Mathf.Cos(a));
                            float yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                            Vector3 lift = Vector3.up * (0.04f * k);
                            if (solid)
                            {
                                b.Box(pivot + lift + dir * 0.5f, new Vector3(0.36f, 0.05f, 0.95f), yaw);
                            }
                            else
                            {
                                b.Box(pivot + lift + dir * 1.02f + Vector3.up * 0.03f, new Vector3(0.36f, 0.05f, 0.14f), yaw); // 鳍尖热光
                            }
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.5f, -0.6f, -BodyHalfZ - 0.25f), Vector3.forward, 0.2f, 0.6f, 10); // 尾部喷口
                            b.Box(new Vector3(side * (BodyHalfX + 0.1f), -0.42f, -0.1f), new Vector3(0.12f, 0.12f, 1.5f), 0f); // 外露管线
                            b.Box(new Vector3(side * (BodyHalfX + 0.1f), -0.42f, 0.62f), new Vector3(0.12f, 0.12f, 0.12f), 0f);
                        }
                        else
                        {
                            b.Cylinder(new Vector3(side * 0.5f, -0.6f, -BodyHalfZ - 0.57f), Vector3.forward, 0.16f, 0.06f, 10); // 喷口内壁热光
                            b.Box(new Vector3(side * 0.5f, -0.6f, -BodyHalfZ - 0.95f), new Vector3(0.24f, 0.12f, 0.7f), 0f);     // 短促热气
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (solid)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            float a = (45f + i * 90f) * Mathf.Deg2Rad;
                            b.Box(new Vector3(Mathf.Sin(a) * 1.05f, -0.3f, Mathf.Cos(a) * 1.05f), new Vector3(0.12f, 0.3f, 0.12f), i * 90f + 45f); // 线圈支架
                        }
                    }
                    else
                    {
                        b.Ring(new Vector3(0f, -0.12f, 0f), 1.18f, 1.4f, 0.07f, 28); // 环绕机身的线圈光环（俯视是一个圆）
                        BuildArcs(b, 1.29f, -0.12f, 6);                              // 美术规则 05 §4：线圈表面细小电弧
                    }
                    break;
            }
        }

        /// <summary>接入口（车顶中后部）竖直射出的青蓝信号光柱 + 底座光圈；俯视是车顶上一个青蓝亮点加一圈光，斜视是一根光柱。</summary>
        private static void BuildSignalBeam(Builder b)
        {
            var port = new Vector3(0f, BodyTopY, -0.35f);
            b.Cylinder(port + Vector3.up * 1.3f, Vector3.up, 0.09f, 2.6f, 8);
            b.Ring(port + Vector3.up * 0.5f, 0.16f, 0.34f, 0.02f, 12); // 悬在车顶上方、高过炮管与剪影件：俯视战略镜头下光柱只是一个点，靠这圈光认出“信号在这台”
        }

        /// <summary>
        /// 线圈表面的细小电弧：沿半径 <paramref name="radius"/> 的线圈均匀取 <paramref name="count"/> 处，每处三段折线（细长条，径向左右错开、上下起伏），
        /// 贴着线圈往外跳一点。静态几何（占位；正式美术可换成闪烁的贴图 / 粒子，归 DEBT-FG1VFX01-01）。
        /// </summary>
        private static void BuildArcs(Builder b, float radius, float y, int count)
        {
            for (int i = 0; i < count; i++)
            {
                float a = (i + 0.5f) * Mathf.PI * 2f / count;
                var radial = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                var tangent = new Vector3(Mathf.Cos(a), 0f, -Mathf.Sin(a));
                Vector3 p0 = new Vector3(0f, y, 0f) + radial * (radius - 0.02f) + Vector3.up * 0.08f;
                Vector3 p1 = p0 + tangent * 0.1f + radial * 0.12f + Vector3.up * 0.06f;
                Vector3 p2 = p1 - tangent * 0.12f + radial * 0.1f - Vector3.up * 0.04f;
                Vector3 p3 = p2 + tangent * 0.1f + radial * 0.12f + Vector3.up * 0.05f;
                Segment(b, p0, p1);
                Segment(b, p1, p2);
                Segment(b, p2, p3);
            }
        }

        private static void Segment(Builder b, Vector3 from, Vector3 to)
        {
            Vector3 d = to - from;
            var flat = new Vector3(d.x, 0f, d.z);
            float yaw = Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
            b.Box((from + to) * 0.5f, new Vector3(0.035f, 0.035f + Mathf.Abs(d.y), flat.magnitude + 0.03f), yaw);
        }

        private static void BuildGun(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float x in new[] { -0.13f, 0f, 0.13f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(x, -0.12f, 0.95f), new Vector3(0.09f, 0.09f, 0.35f), 0f); // 炮管前伸
                        }
                        else
                        {
                            b.Box(new Vector3(x, -0.12f, 0.62f), new Vector3(0.1f, 0.1f, 0.5f), 0f);    // 枪管发红
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.3f, -0.12f, 0.55f), new Vector3(0.12f, 0.16f, 0.3f), 0f); // 炮管两侧冷却液排口
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.38f, -0.12f, 0.55f), new Vector3(0.05f, 0.12f, 0.22f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.12f, 0.7f), 0.2f, 0.3f, 0.05f, 14, Vector3.forward); // 炮管外的加速线圈
                        b.Ring(new Vector3(0f, -0.12f, 0.95f), 0.2f, 0.3f, 0.05f, 14, Vector3.forward);
                    }
                    break;
            }
        }

        private static void BuildBeam(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.1f, 0.95f), new Vector3(0.42f, 0.24f, 0.3f), 0f); // 发射器前伸
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.1f, 1.12f), new Vector3(0.36f, 0.2f, 0.05f), 0f); // 聚焦口红热
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, 0.08f, 0.45f), new Vector3(0.1f, 0.1f, 0.8f), 0f); // 顶部冷却管
                    }
                    else
                    {
                        b.Box(new Vector3(0f, 0.08f, 0.9f), new Vector3(0.14f, 0.14f, 0.12f), 0f);
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        foreach (float z in new[] { 0.6f, 0.85f, 1.1f })
                        {
                            b.Ring(new Vector3(0f, -0.1f, z), 0.26f, 0.36f, 0.04f, 14, Vector3.forward); // 同心聚焦线圈环
                        }
                    }
                    break;
            }
        }

        private static void BuildRepair(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.05f, 0.85f), new Vector3(0.36f, 0.3f, 0.2f), 0f); // 发射头前推
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.05f, 0.98f), new Vector3(0.3f, 0.24f, 0.05f), 0f);
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0.32f, -0.05f, 0.6f), Vector3.forward, 0.08f, 0.4f, 8); // 侧挂喷嘴
                    }
                    else
                    {
                        b.Cylinder(new Vector3(0.32f, -0.05f, 0.82f), Vector3.forward, 0.07f, 0.05f, 8);
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.05f, 0.85f), 0.24f, 0.34f, 0.05f, 14, Vector3.forward);
                    }
                    break;
            }
        }

        private static void BuildCannon(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.14f, 1.45f), new Vector3(0.22f, 0.22f, 0.3f), 0f); // 炮口制退器前伸
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.14f, 0.85f), new Vector3(0.2f, 0.2f, 0.9f), 0f);   // 长炮管发红
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.2f, -0.14f, 1.4f), new Vector3(0.14f, 0.18f, 0.16f), 0f); // 制退器排气口
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.33f, -0.14f, 1.4f), new Vector3(0.14f, 0.1f, 0.12f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        foreach (float z in new[] { 0.6f, 0.95f, 1.3f })
                        {
                            b.Ring(new Vector3(0f, -0.14f, z), 0.2f, 0.3f, 0.05f, 14, Vector3.forward); // 沿炮管的电磁加速线圈
                        }
                    }
                    break;
            }
        }

        private static void BuildDash(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.62f, BodyHalfZ + 0.3f), new Vector3(1.3f, 0.3f, 0.2f), 0f); // 撞角前伸
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.62f, BodyHalfZ + 0.42f), new Vector3(1.2f, 0.12f, 0.06f), 0f); // 撞角刃口发红
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.35f, -0.4f, -BodyHalfZ + 0.1f), Vector3.forward, 0.12f, 0.35f, 8); // 推进器喷口
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.35f, -0.4f, -BodyHalfZ - 0.25f), new Vector3(0.18f, 0.12f, 0.4f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.62f, BodyHalfZ + 0.3f), 0.5f, 0.62f, 0.05f, 16); // 撞角外的电磁环
                    }
                    break;
            }
        }

        private static void BuildMarker(Builder b, MorphMask cat, bool solid)
        {
            var mast = new Vector3(-0.45f, BodyTopY, -0.5f);
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(mast + new Vector3(0f, 0.55f, 0f), new Vector3(0.07f, 1.1f, 0.07f), 0f); // 天线升起
                        b.Box(mast + new Vector3(0f, 1.05f, 0f), new Vector3(0.5f, 0.05f, 0.08f), 0f);
                    }
                    else
                    {
                        b.Box(mast + new Vector3(0f, 1.15f, 0f), new Vector3(0.18f, 0.18f, 0.18f), 0f); // 指示头亮起
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Box(mast + new Vector3(0.15f, 0.1f, 0f), new Vector3(0.18f, 0.2f, 0.18f), 0f); // 天线基座排口
                    }
                    else
                    {
                        b.Box(mast + new Vector3(0.26f, 0.1f, 0f), new Vector3(0.05f, 0.14f, 0.14f), 0f);
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(mast + new Vector3(0f, 0.45f, 0f), 0.2f, 0.3f, 0.04f, 14); // 天线外的场环
                    }
                    break;
            }
        }

        // ── FG2-VFX-02：其余 10 个作战组件的三套状态（占位低模，一件一网格；正式模型按“整件换网格变体”替换，DEBT-FG2VFX02-01）──
        // 每个组件三类状态各占自己的方位：形变态 = 自身部件展开 / 前伸 + 红热，喷口态 = 管线 / 排口 + 橙色热光，线圈态 = 绕着自身关键部位的青蓝线圈。

        /// <summary>液压刺锤（格斗）：车头一根液压刺杆。</summary>
        private static void BuildRam(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.2f, 1.3f), new Vector3(0.16f, 0.16f, 0.8f), 0f);  // 刺杆伸出
                        b.Box(new Vector3(0f, -0.2f, 1.75f), new Vector3(0.3f, 0.3f, 0.12f), 0f);  // 锤头
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.2f, 1.86f), new Vector3(0.22f, 0.22f, 0.1f), 0f); // 锤头红热
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.24f, -0.2f, 1.05f), Vector3.forward, 0.08f, 0.6f, 8); // 两侧液压缸
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.24f, -0.2f, 0.7f), new Vector3(0.1f, 0.1f, 0.12f), 0f);  // 缸尾泄压热光
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.2f, 1.1f), 0.14f, 0.24f, 0.04f, 12, Vector3.forward);
                        b.Ring(new Vector3(0f, -0.2f, 1.45f), 0.14f, 0.24f, 0.04f, 12, Vector3.forward);
                    }
                    break;
            }
        }

        /// <summary>推铲（格斗·扇形）：车头一面宽铲。</summary>
        private static void BuildShovel(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.62f, -0.55f, BodyHalfZ + 0.3f), new Vector3(0.6f, 0.26f, 0.08f), side * -25f); // 铲翼向两侧展开
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.66f, -0.66f, BodyHalfZ + 0.4f), new Vector3(0.62f, 0.05f, 0.06f), side * -25f); // 铲刃红热
                        }
                    }
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.55f, BodyHalfZ + 0.2f), new Vector3(0.7f, 0.26f, 0.08f), 0f);
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.38f, BodyHalfZ + 0.1f), new Vector3(1.1f, 0.08f, 0.08f), 0f); // 铲背横管
                    }
                    else
                    {
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * 0.6f, -0.38f, BodyHalfZ + 0.1f), new Vector3(0.1f, 0.1f, 0.1f), 0f); // 横管两端喷口
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Box(new Vector3(0f, -0.45f, BodyHalfZ + 0.26f), new Vector3(0.9f, 0.05f, 0.05f), 0f); // 铲面电磁吸附条
                        b.Ring(new Vector3(0f, -0.45f, BodyHalfZ + 0.3f), 0.42f, 0.5f, 0.03f, 16);
                    }
                    break;
            }
        }

        /// <summary>蜂群无人机舱（无人机）：车顶一个舱。</summary>
        private static void BuildDroneBay(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.5f, -0.2f, -0.05f), new Vector3(0.36f, 0.04f, 0.8f), 0f); // 舱门向两侧打开
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.18f, -0.2f, -0.05f), new Vector3(0.05f, 0.05f, 0.8f), 0f); // 弹射导轨红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0f, -0.18f, -0.62f), Vector3.forward, 0.1f, 0.35f, 8); // 舱尾排气管
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.18f, -0.88f), new Vector3(0.16f, 0.1f, 0.2f), 0f);
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.1f, -0.05f), 0.26f, 0.34f, 0.03f, 16);  // 舱口导引线圈
                        b.Ring(new Vector3(0f, -0.02f, -0.05f), 0.14f, 0.2f, 0.03f, 12);
                    }
                    break;
            }
        }

        /// <summary>电晕场（力场）：车身四角的放电极。</summary>
        private static void BuildCorona(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    for (int i = 0; i < 4; i++)
                    {
                        float x = (i % 2 == 0 ? -1f : 1f) * (BodyHalfX - 0.1f);
                        float z = (i < 2 ? -1f : 1f) * (BodyHalfZ - 0.15f);
                        if (solid)
                        {
                            b.Box(new Vector3(x, 0.0f, z), new Vector3(0.1f, 0.7f, 0.1f), 0f); // 放电极升起
                        }
                        else
                        {
                            b.Box(new Vector3(x, 0.38f, z), new Vector3(0.16f, 0.1f, 0.16f), 0f); // 极尖红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0f, -0.15f, -0.45f), Vector3.up, 0.18f, 0.4f, 10); // 背部冷却罐
                    }
                    else
                    {
                        b.Cylinder(new Vector3(0f, 0.07f, -0.45f), Vector3.up, 0.12f, 0.05f, 10);
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.3f, 0f), 0.88f, 1.0f, 0.04f, 24); // 贴着车身的一圈电晕
                    }
                    break;
            }
        }

        /// <summary>喷洒器（布区·池）：车顶一支喷杆。</summary>
        private static void BuildSprayer(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.05f, 1.1f), new Vector3(0.1f, 0.1f, 0.9f), 0f, -12f); // 喷杆前伸上扬
                    }
                    else
                    {
                        b.Box(new Vector3(0f, 0.05f, 1.56f), new Vector3(0.2f, 0.12f, 0.1f), 0f);        // 喷嘴红热
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0f, -0.2f, -0.2f), Vector3.forward, 0.2f, 0.7f, 10); // 车顶药罐
                    }
                    else
                    {
                        foreach (float x in new[] { -0.12f, 0.12f })
                        {
                            b.Box(new Vector3(x, -0.1f, 1.72f), new Vector3(0.08f, 0.08f, 0.24f), 0f); // 喷出的液柱
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.02f, 1.3f), 0.1f, 0.2f, 0.04f, 12, Vector3.forward); // 喷嘴雾化线圈
                        b.Ring(new Vector3(0f, -0.2f, -0.2f), 0.22f, 0.3f, 0.03f, 14, Vector3.forward);
                    }
                    break;
            }
        }

        /// <summary>旋刃环（格斗·环绕）：绕车身的一圈旋刃。</summary>
        private static void BuildOrbit(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    for (int i = 0; i < 4; i++)
                    {
                        float a = (i * 90f) * Mathf.Deg2Rad;
                        var dir = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                        if (solid)
                        {
                            b.Box(dir * 1.0f + Vector3.up * -0.3f, new Vector3(0.5f, 0.04f, 0.12f), i * 90f + 30f); // 刀片外伸
                        }
                        else
                        {
                            b.Box(dir * 1.22f + Vector3.up * -0.27f, new Vector3(0.22f, 0.04f, 0.1f), i * 90f + 30f); // 刃尖红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    for (int i = 0; i < 4; i++)
                    {
                        float a = (45f + i * 90f) * Mathf.Deg2Rad;
                        var dir = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                        if (solid)
                        {
                            b.Cylinder(dir * 0.9f + Vector3.up * -0.45f, Vector3.up, 0.07f, 0.2f, 8); // 刃轴润滑喷嘴
                        }
                        else
                        {
                            b.Box(dir * 1.02f + Vector3.up * -0.4f, new Vector3(0.1f, 0.06f, 0.1f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.32f, 0f), 0.92f, 1.02f, 0.03f, 24); // 刀盘电磁驱动环
                    }
                    break;
            }
        }

        /// <summary>哨戒桩（无人机·定点）：车尾一排待插的桩。</summary>
        private static void BuildSentry(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float x in new[] { -0.3f, 0f, 0.3f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(x, 0.05f, -0.6f), new Vector3(0.08f, 0.8f, 0.08f), 0f); // 桩架竖起
                        }
                        else
                        {
                            b.Box(new Vector3(x, 0.5f, -0.6f), new Vector3(0.14f, 0.1f, 0.14f), 0f);  // 桩顶信标红
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * (BodyHalfX + 0.08f), -0.45f, -0.55f), Vector3.forward, 0.09f, 0.4f, 8); // 侧挂打桩气罐
                        }
                        else
                        {
                            b.Box(new Vector3(side * (BodyHalfX + 0.08f), -0.45f, -0.85f), new Vector3(0.1f, 0.08f, 0.16f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        foreach (float x in new[] { -0.3f, 0f, 0.3f })
                        {
                            b.Ring(new Vector3(x, 0.2f, -0.6f), 0.08f, 0.14f, 0.02f, 10); // 桩身线圈
                        }
                    }
                    break;
            }
        }

        /// <summary>震荡脉冲器（布区·脉冲）：车底的震荡盘。</summary>
        private static void BuildPulser(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0f, -0.1f, 0.35f), Vector3.up, 0.3f, 0.3f, 12); // 电容柱升起
                    }
                    else
                    {
                        b.Ring(new Vector3(0f, -0.72f, 0f), 0.75f, 0.9f, 0.03f, 20);            // 车底震荡盘外沿红热
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * (BodyHalfX + 0.12f), -0.6f, 0.2f), new Vector3(0.14f, 0.2f, 0.5f), 0f); // 侧面泄压口
                        }
                        else
                        {
                            b.Box(new Vector3(side * (BodyHalfX + 0.24f), -0.6f, 0.2f), new Vector3(0.1f, 0.1f, 0.4f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, 0.08f, 0.35f), 0.34f, 0.44f, 0.03f, 16); // 电容柱顶部线圈
                        b.Ring(new Vector3(0f, -0.1f, 0.35f), 0.34f, 0.44f, 0.03f, 16);
                    }
                    break;
            }
        }

        /// <summary>拆解钳（格斗·拆解）：车头一对钳颚。</summary>
        private static void BuildClaw(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.3f, -0.3f, 1.25f), new Vector3(0.12f, 0.14f, 0.75f), side * 18f); // 钳颚张开
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.42f, -0.3f, 1.6f), new Vector3(0.1f, 0.12f, 0.14f), side * 18f);  // 颚尖红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.2f, -0.12f, 1.0f), new Vector3(0.06f, 0.06f, 0.6f), 0f); // 钳臂液压管
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.2f, -0.12f, 0.66f), new Vector3(0.1f, 0.1f, 0.1f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.3f, 1.35f), 0.16f, 0.26f, 0.03f, 14, Vector3.forward); // 钳口磁吸线圈
                    }
                    break;
            }
        }

        /// <summary>尖刺外装（功能·反伤）：车身两侧的尖刺板。</summary>
        private static void BuildSpikes(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        foreach (float z in new[] { -0.45f, 0.05f, 0.55f })
                        {
                            if (solid)
                            {
                                b.Box(new Vector3(side * (BodyHalfX + 0.2f), -0.5f, z), new Vector3(0.4f, 0.06f, 0.06f), 0f); // 尖刺外伸
                            }
                            else
                            {
                                b.Box(new Vector3(side * (BodyHalfX + 0.42f), -0.5f, z), new Vector3(0.1f, 0.07f, 0.07f), 0f); // 刺尖红热
                            }
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * (BodyHalfX + 0.05f), -0.28f, -0.2f), new Vector3(0.08f, 0.1f, 0.6f), 0f); // 侧板冷却管
                        }
                        else
                        {
                            b.Box(new Vector3(side * (BodyHalfX + 0.05f), -0.28f, -0.56f), new Vector3(0.1f, 0.1f, 0.1f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * (BodyHalfX + 0.02f), -0.42f, 0.05f), new Vector3(0.05f, 0.05f, 1.3f), 0f); // 侧板放电条
                        }
                    }
                    break;
            }
        }

        // ── DEBT-EMG4E2E01-02：阵营标志（5）与独特（4）共 9 个作战组件的三套状态（占位低模，一件一网格，与上述 16 个同规范）──

        /// <summary>干扰发射器（静默·力场）：车顶三向干扰棱柱天线阵。</summary>
        private static void BuildJammer(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    for (int i = 0; i < 3; i++)
                    {
                        float deg = i * 120f;
                        float a = deg * Mathf.Deg2Rad;
                        var dir = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                        if (solid)
                        {
                            b.Box(new Vector3(dir.x * 0.34f, -0.02f, dir.z * 0.34f + 0.05f), new Vector3(0.08f, 0.68f, 0.12f), deg, -18f); // 三向干扰天线展开
                        }
                        else
                        {
                            b.Box(new Vector3(dir.x * 0.44f, 0.32f, dir.z * 0.44f + 0.05f), new Vector3(0.12f, 0.12f, 0.12f), deg); // 天线顶端红热晶核
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.32f, -0.22f, -0.35f), new Vector3(0.14f, 0.14f, 0.56f), 0f); // 顶部冷却管束
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.32f, -0.22f, -0.68f), new Vector3(0.12f, 0.1f, 0.12f), 0f); // 后端热排口
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, 0.12f, 0.05f), 0.32f, 0.42f, 0.03f, 14); // 干扰天线外围谐振环
                        b.Ring(new Vector3(0f, -0.14f, 0.05f), 0.54f, 0.64f, 0.03f, 14);
                    }
                    break;
            }
        }

        /// <summary>驻锄曲射炮（铸造·射弹重炮）：大仰角短粗曲射炮管 + 车尾双侧驻锄。</summary>
        private static void BuildBraceMortar(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, 0.04f, 0.72f), new Vector3(0.28f, 0.28f, 0.85f), 0f, -35f); // 大仰角曲射炮管
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * 0.58f, -0.68f, -BodyHalfZ - 0.18f), new Vector3(0.18f, 0.26f, 0.36f), side * 18f); // 尾部驻锄展开
                        }
                    }
                    else
                    {
                        b.Box(new Vector3(0f, 0.3f, 1.06f), new Vector3(0.24f, 0.24f, 0.12f), 0f, -35f); // 炮口内膛红热
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.28f, -0.12f, 0.38f), Vector3.forward, 0.09f, 0.56f, 8); // 两侧液压复进缸
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.28f, -0.12f, 0.04f), new Vector3(0.12f, 0.1f, 0.12f), 0f); // 复进缸尾泄压热光
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, 0.02f, 0.64f), 0.22f, 0.32f, 0.04f, 12, new Vector3(0f, 0.57f, 0.82f)); // 沿曲射管助推线圈
                        b.Ring(new Vector3(0f, 0.2f, 0.9f), 0.22f, 0.32f, 0.04f, 12, new Vector3(0f, 0.57f, 0.82f));
                    }
                    break;
            }
        }

        /// <summary>喷淋臂（澄净·布区）：车顶双节折叠酸液喷淋臂。</summary>
        private static void BuildSprayArm(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, 0.02f, 0.65f), new Vector3(0.14f, 0.12f, 0.72f), 0f, -16f); // 伸展主臂
                        b.Box(new Vector3(0f, 0.08f, 1.24f), new Vector3(0.46f, 0.1f, 0.18f), 0f);        // 扁宽雾化横喷头
                    }
                    else
                    {
                        b.Box(new Vector3(0f, 0.08f, 1.38f), new Vector3(0.42f, 0.08f, 0.08f), 0f);       // 喷头前沿红热
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.24f, -0.18f, -0.15f), Vector3.forward, 0.14f, 0.68f, 8); // 背部双联药罐
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.16f, 0.04f, 1.48f), new Vector3(0.1f, 0.08f, 0.22f), 0f); // 双股加压喷流热光
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, 0.04f, 0.82f), 0.14f, 0.23f, 0.03f, 12, Vector3.forward); // 喷臂静电导流环
                        b.Ring(new Vector3(0f, 0.08f, 1.1f), 0.14f, 0.23f, 0.03f, 12, Vector3.forward);
                    }
                    break;
            }
        }

        /// <summary>环形喷淋架（澄净·固定底盘专属布区）：中心转轴立柱 + 两侧对称长喷淋横臂。</summary>
        private static void BuildRingSprinkler(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0f, -0.02f, 0f), Vector3.up, 0.16f, 0.64f, 10); // 中心旋转立柱升起
                        b.Box(new Vector3(0f, 0.22f, 0f), new Vector3(1.88f, 0.08f, 0.12f), 0f); // 双侧长喷淋横臂
                    }
                    else
                    {
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * 0.96f, 0.22f, 0f), new Vector3(0.14f, 0.14f, 0.18f), 0f); // 双臂端喷头红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.42f, -0.22f, 0f), Vector3.up, 0.14f, 0.34f, 8); // 底座两侧加压水箱
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.78f, 0.14f, 0.14f), new Vector3(0.18f, 0.08f, 0.14f), 0f); // 旋转喷口橙热
                            b.Box(new Vector3(side * 0.78f, 0.14f, -0.14f), new Vector3(0.18f, 0.08f, 0.14f), 0f);
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, 0.16f, 0f), 0.32f, 0.42f, 0.03f, 14); // 立柱中心导电引导环
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Ring(new Vector3(side * 0.86f, 0.22f, 0f), 0.12f, 0.2f, 0.03f, 10); // 臂端雾化磁环
                        }
                    }
                    break;
            }
        }

        /// <summary>蓄热连射枪（超频·射弹）：四管旋转加特林枪束 + 双侧高压排气栅。</summary>
        private static void BuildHeatRepeater(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float x in new[] { -0.14f, 0.14f })
                    {
                        foreach (float y in new[] { -0.2f, -0.02f })
                        {
                            if (solid)
                            {
                                b.Box(new Vector3(x, y, 0.92f), new Vector3(0.08f, 0.08f, 0.68f), 0f); // 四管旋转枪束前伸
                            }
                            else
                            {
                                b.Box(new Vector3(x, y, 1.06f), new Vector3(0.09f, 0.09f, 0.46f), 0f); // 蓄热枪管发红
                            }
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.34f, -0.12f, 0.48f), new Vector3(0.14f, 0.2f, 0.48f), side * 12f); // 双侧超频排气罩
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.44f, -0.12f, 0.46f), new Vector3(0.1f, 0.12f, 0.34f), side * 12f); // 高压泄热橙光
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.11f, 0.78f), 0.22f, 0.32f, 0.04f, 14, Vector3.forward); // 多管枪束加速环
                        b.Ring(new Vector3(0f, -0.11f, 1.14f), 0.22f, 0.32f, 0.04f, 14, Vector3.forward);
                    }
                    break;
            }
        }

        /// <summary>震地裂岩炮 / 掘进钻头（独特·格斗破甲）：车头前伸三阶钻锥裂岩头。</summary>
        private static void BuildWormDrill(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.28f, 1.06f), new Vector3(0.42f, 0.36f, 0.34f), 0f); // 钻体基阶
                        b.Box(new Vector3(0f, -0.28f, 1.38f), new Vector3(0.3f, 0.26f, 0.3f), 0f);   // 钻体中阶
                        b.Box(new Vector3(0f, -0.28f, 1.66f), new Vector3(0.16f, 0.16f, 0.26f), 0f); // 钻尖前阶
                    }
                    else
                    {
                        b.Box(new Vector3(0f, -0.28f, 1.78f), new Vector3(0.2f, 0.2f, 0.16f), 0f);   // 钻尖红热
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * 0.22f, -0.28f, 1.32f), new Vector3(0.06f, 0.1f, 0.44f), side * -12f); // 螺旋切削刃红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.3f, -0.26f, 0.88f), Vector3.forward, 0.1f, 0.5f, 8); // 驱动液压马达缸
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.3f, -0.26f, 0.56f), new Vector3(0.12f, 0.12f, 0.14f), 0f); // 排渣泄压口
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.28f, 1.08f), 0.24f, 0.34f, 0.04f, 12, Vector3.forward); // 同轴冲击加速环
                        b.Ring(new Vector3(0f, -0.28f, 1.42f), 0.18f, 0.27f, 0.04f, 12, Vector3.forward);
                    }
                    break;
            }
        }

        /// <summary>旧时代重型榴弹炮（独特·射弹重炮）：厚重炮盾 + 超长榴弹炮管。</summary>
        private static void BuildHeritageHowitzer(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.06f, 0.96f), new Vector3(0.26f, 0.26f, 1.1f), 0f, -14f); // 超长榴弹炮管
                        b.Box(new Vector3(0f, 0.08f, 1.56f), new Vector3(0.36f, 0.32f, 0.24f), 0f, -14f); // 重型炮口制退器
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * 0.36f, -0.14f, 0.42f), new Vector3(0.18f, 0.34f, 0.14f), side * -15f); // 炮盾侧翼外展
                        }
                    }
                    else
                    {
                        b.Box(new Vector3(0f, 0.0f, 1.18f), new Vector3(0.24f, 0.24f, 0.64f), 0f, -14f); // 炮管膛壁红热
                    }
                    break;
                case MorphMask.Fluid:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Cylinder(new Vector3(side * 0.26f, -0.12f, 0.62f), Vector3.forward, 0.11f, 0.56f, 8); // 双腔液气缓冲罐
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.32f, 0.08f, 1.54f), new Vector3(0.16f, 0.12f, 0.16f), 0f); // 制退器侧向排焰
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, -0.08f, 0.72f), 0.22f, 0.32f, 0.04f, 12, Vector3.forward); // 三道膛压稳定线圈
                        b.Ring(new Vector3(0f, -0.02f, 1.06f), 0.22f, 0.32f, 0.04f, 12, Vector3.forward);
                        b.Ring(new Vector3(0f, 0.05f, 1.38f), 0.22f, 0.32f, 0.04f, 12, Vector3.forward);
                    }
                    break;
            }
        }

        /// <summary>旧时代电磁轨道炮（独特·射弹光束）：平行双导轨长炮身 + 后端电容舱。</summary>
        private static void BuildHeritageRailgun(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    foreach (float side in new[] { -1f, 1f })
                    {
                        if (solid)
                        {
                            b.Box(new Vector3(side * 0.18f, -0.08f, 1.02f), new Vector3(0.1f, 0.16f, 1.24f), 0f); // 平行双导轨前伸
                            b.Box(new Vector3(side * 0.34f, -0.14f, 0.18f), new Vector3(0.18f, 0.24f, 0.44f), 0f); // 后端电容舱展开
                        }
                        else
                        {
                            b.Box(new Vector3(side * 0.11f, -0.08f, 1.1f), new Vector3(0.05f, 0.1f, 1.06f), 0f); // 双导轨内槽红热
                        }
                    }
                    break;
                case MorphMask.Fluid:
                    if (solid)
                    {
                        b.Box(new Vector3(0f, -0.22f, 0.72f), new Vector3(0.18f, 0.1f, 1.05f), 0f); // 导轨下方超导液冷管
                    }
                    else
                    {
                        foreach (float side in new[] { -1f, 1f })
                        {
                            b.Box(new Vector3(side * 0.22f, -0.22f, 0.14f), new Vector3(0.12f, 0.1f, 0.22f), 0f); // 后端双排冷口
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        foreach (float z in new[] { 0.68f, 1.04f, 1.4f })
                        {
                            b.Ring(new Vector3(0f, -0.08f, z), 0.24f, 0.34f, 0.04f, 12, Vector3.forward); // 三组磁加速箍
                        }
                        b.Box(new Vector3(0f, -0.08f, 1.12f), new Vector3(0.06f, 0.06f, 0.96f), 0f); // 导轨间电弧核心条
                    }
                    break;
            }
        }

        /// <summary>穹顶护盾发生器（独特·力场偏折）：四瓣外张穹顶骨架 + 双层穹顶投影环。</summary>
        private static void BuildHeritageDome(Builder b, MorphMask cat, bool solid)
        {
            switch (cat)
            {
                case MorphMask.Limiter:
                    if (solid)
                    {
                        b.Cylinder(new Vector3(0f, -0.04f, 0f), Vector3.up, 0.22f, 0.44f, 10); // 中心穹顶投射柱
                        for (int i = 0; i < 4; i++)
                        {
                            float deg = 45f + i * 90f;
                            float a = deg * Mathf.Deg2Rad;
                            var dir = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                            b.Box(new Vector3(dir.x * 0.46f, -0.04f, dir.z * 0.46f), new Vector3(0.16f, 0.36f, 0.1f), deg, 24f); // 四瓣花萼外张
                        }
                    }
                    else
                    {
                        b.Box(new Vector3(0f, 0.24f, 0f), new Vector3(0.24f, 0.14f, 0.24f), 0f); // 投射核心红热
                    }
                    break;
                case MorphMask.Fluid:
                    for (int i = 0; i < 4; i++)
                    {
                        float deg = i * 90f;
                        float a = deg * Mathf.Deg2Rad;
                        var dir = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                        if (solid)
                        {
                            b.Cylinder(new Vector3(dir.x * 0.42f, -0.22f, dir.z * 0.42f), Vector3.up, 0.08f, 0.28f, 8); // 四组稳压冷却阀
                        }
                        else
                        {
                            b.Box(new Vector3(dir.x * 0.54f, -0.2f, dir.z * 0.54f), new Vector3(0.1f, 0.1f, 0.1f), deg); // 阀口泄压热光
                        }
                    }
                    break;
                case MorphMask.Electromagnetic:
                    if (!solid)
                    {
                        b.Ring(new Vector3(0f, 0.02f, 0f), 0.52f, 0.64f, 0.03f, 16); // 下层穹顶投影环
                        b.Ring(new Vector3(0f, 0.22f, 0f), 0.26f, 0.36f, 0.03f, 14); // 上层穹顶收束环
                    }
                    break;
            }
        }

        /// <summary>程序网格拼装：长方体、圆柱、圆环（每面独立法线）。只在第一次用到某件时构建一次。</summary>
        private sealed class Builder
        {
            private readonly List<Vector3> _v = new List<Vector3>(256);
            private readonly List<Vector3> _n = new List<Vector3>(256);
            private readonly List<int> _t = new List<int>(512);

            public int VertexCount => _v.Count;

            public Mesh ToMesh(string name)
            {
                var m = new Mesh { name = name, hideFlags = HideFlags.DontSave };
                m.SetVertices(_v);
                m.SetNormals(_n);
                m.SetTriangles(_t, 0);
                m.RecalculateBounds();
                m.UploadMeshData(false);
                return m;
            }

            private void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                Vector3 n = Vector3.Cross(b - a, c - a).normalized;
                int i = _v.Count;
                _v.Add(a); _v.Add(b); _v.Add(c); _v.Add(d);
                _n.Add(n); _n.Add(n); _n.Add(n); _n.Add(n);
                _t.Add(i); _t.Add(i + 1); _t.Add(i + 2);
                _t.Add(i); _t.Add(i + 2); _t.Add(i + 3);
            }

            private void Tri(Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 n = Vector3.Cross(b - a, c - a).normalized;
                int i = _v.Count;
                _v.Add(a); _v.Add(b); _v.Add(c);
                _n.Add(n); _n.Add(n); _n.Add(n);
                _t.Add(i); _t.Add(i + 1); _t.Add(i + 2);
            }

            /// <summary>长方体：中心、尺寸（局部 X 宽 / Y 高 / Z 长）、绕 Y 轴偏航角、绕 X 轴俯仰角（负 = 抬头）。</summary>
            public void Box(Vector3 c, Vector3 size, float yawDeg, float pitchDeg = 0f)
            {
                Quaternion q = Quaternion.Euler(pitchDeg, yawDeg, 0f);
                Vector3 h = size * 0.5f;
                Vector3 P(float x, float y, float z) => c + q * new Vector3(x * h.x, y * h.y, z * h.z);
                Quad(P(-1, -1, 1), P(1, -1, 1), P(1, 1, 1), P(-1, 1, 1));     // 前
                Quad(P(1, -1, -1), P(-1, -1, -1), P(-1, 1, -1), P(1, 1, -1)); // 后
                Quad(P(1, -1, 1), P(1, -1, -1), P(1, 1, -1), P(1, 1, 1));     // 右
                Quad(P(-1, -1, -1), P(-1, -1, 1), P(-1, 1, 1), P(-1, 1, -1)); // 左
                Quad(P(-1, 1, 1), P(1, 1, 1), P(1, 1, -1), P(-1, 1, -1));     // 顶
                Quad(P(-1, -1, -1), P(1, -1, -1), P(1, -1, 1), P(-1, -1, 1)); // 底
            }

            /// <summary>圆柱：中心、轴向、半径、长度、分段数（两端封口）。</summary>
            public void Cylinder(Vector3 c, Vector3 axis, float radius, float length, int segments)
            {
                Basis(axis, out Vector3 u, out Vector3 w);
                Vector3 half = axis.normalized * (length * 0.5f);
                for (int i = 0; i < segments; i++)
                {
                    float a0 = i * Mathf.PI * 2f / segments;
                    float a1 = (i + 1) * Mathf.PI * 2f / segments;
                    Vector3 r0 = (u * Mathf.Cos(a0) + w * Mathf.Sin(a0)) * radius;
                    Vector3 r1 = (u * Mathf.Cos(a1) + w * Mathf.Sin(a1)) * radius;
                    Quad(c - half + r0, c - half + r1, c + half + r1, c + half + r0);
                    Tri(c + half, c + half + r0, c + half + r1);
                    Tri(c - half, c - half + r1, c - half + r0);
                }
            }

            /// <summary>圆环（扁平环形截面）：中心、内外半径、半厚度、分段数、环所在平面的法线（默认竖直，俯视是一个圆）。</summary>
            public void Ring(Vector3 c, float inner, float outer, float halfThickness, int segments, Vector3 normal = default)
            {
                Vector3 axis = normal == default ? Vector3.up : normal.normalized;
                Basis(axis, out Vector3 u, out Vector3 w);
                Vector3 up = axis * halfThickness;
                for (int i = 0; i < segments; i++)
                {
                    float a0 = i * Mathf.PI * 2f / segments;
                    float a1 = (i + 1) * Mathf.PI * 2f / segments;
                    Vector3 d0 = u * Mathf.Cos(a0) + w * Mathf.Sin(a0);
                    Vector3 d1 = u * Mathf.Cos(a1) + w * Mathf.Sin(a1);
                    Vector3 i0 = c + d0 * inner, i1 = c + d1 * inner, o0 = c + d0 * outer, o1 = c + d1 * outer;
                    // 顺序保证 Cross(b - a, c - a) 朝外（Unity 以从外侧看顺时针为正面）。
                    Quad(o0 + up, o1 + up, i1 + up, i0 + up);         // 顶
                    Quad(i0 - up, i1 - up, o1 - up, o0 - up);         // 底
                    Quad(o1 - up, o1 + up, o0 + up, o0 - up);         // 外
                    Quad(i0 - up, i0 + up, i1 + up, i1 - up);         // 内
                }
            }

            private static void Basis(Vector3 axis, out Vector3 u, out Vector3 w)
            {
                Vector3 n = axis.normalized;
                Vector3 seed = Mathf.Abs(Vector3.Dot(n, Vector3.up)) > 0.9f ? Vector3.right : Vector3.up;
                u = Vector3.Cross(n, seed).normalized;
                w = Vector3.Cross(n, u).normalized;
            }
        }
    }
}
