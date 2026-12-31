using System;
using System.Runtime.InteropServices;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 常量定义：严格遵守 grid.chunk_size = 32 永久冻结与 36x36 Halo / 34x34 控制图契约。
    /// </summary>
    public static class TerrainV6Const
    {
        public const int ChunkSize = 32;
        public const int ChunkCells = ChunkSize * ChunkSize;
        public const int Halo = 2;
        public const int WorkSize = ChunkSize + Halo * 2; // 36
        public const int WorkCells = WorkSize * WorkSize;  // 1296
        public const int MeshHaloMargin = 2;
        public const int MeshHaloSize = ChunkSize + MeshHaloMargin * 2; // 36
        public const int MeshHaloCells = MeshHaloSize * MeshHaloSize;   // 1296
        public const int ControlSize = ChunkSize + 2;      // 34
        public const int ControlCells = ControlSize * ControlSize; // 1156
        public const int BucketSpanChunks = 4;             // 4x4 Chunk = 128x128m CSR 空间桶
        public const int MaxBiomesPerPlanet = 16;
        public const int JobRingSlots = 8;
        public const int MinVersion = 6;
        public const float DefaultTierStepMeters = 2.0f;
        public const float DefaultWaterLevelY = -0.45f;
    }

    /// <summary>
    /// 逻辑地形编码（对齐 fg.TbGridTerrain：0..10 永久冻结，11..18 追加，19..31 预留异星）。
    /// </summary>
    public static class TerrainCodeV6
    {
        public const byte Buildable = 0;
        public const byte Water = 1;
        public const byte Oil = 2;
        public const byte OreMetal = 3;
        public const byte OreRare = 4;
        public const byte Ruin = 5;
        public const byte Cliff = 6;
        public const byte Scorched = 7;
        public const byte Glazed = 8;
        public const byte Frozen = 9;
        public const byte Meltpit = 10;

        public const byte DeepWater = 11;
        public const byte Coast = 12;
        public const byte AcidMarsh = 13;
        public const byte LowCliff = 14;
        public const byte Ramp = 15;
        public const byte Road = 16;
        public const byte CoverWall = 17;
        public const byte IceBridge = 18;

        public const byte AlienReservedMin = 19;
        public const byte MaxCode = 31;
    }

    /// <summary>地球与通用星球生态编号常量（0..15，严禁在第三幕揭示前于生成期输出 WhiteTideBeachhead=5）。</summary>
    public static class BiomeIdV6
    {
        public const byte ReturnValley = 0;
        public const byte ShatteredCity = 1;
        public const byte FoundryOutpost = 2;
        public const byte SedimentLake = 3;
        public const byte HeatDeathDatacity = 4;
        public const byte WhiteTideBeachhead = 5; // 运行时事件激活，生成期严禁产出（FGR-GEN-041）
        public const byte WastelandFringe = 6;
        public const byte OceanShelf = 7;
        public const byte OvergrownJungle = 8;    // 蔓生丛林（潮湿腐殖土 + 苔草 + 攀藤废墟）
        public const byte TemperateValley = 9;    // 温带草甸河谷（近水草甸 + 湿润河岸）
        public const byte PolarIcefield = 10;     // 极地冰原（风蚀雪脊 + 蓝冰裂谷 + 地热硫磺彩池 + 冰封断桥铁塔）
        public const byte RedRockDesert = 11;     // 风蚀红岩荒漠（红砂岩雅丹断崖 + 新月沙丘 + 干涸辫状河床 + 断裂巨型管线）
    }

    /// <summary>地标锚点类别常量（对应 PlannedLandmarkSlot.Category）。</summary>
    public static class LandmarkCategoryV6
    {
        public const byte Core = 0;
        public const byte FactionEntry = 1;
        public const byte InteriorGate = 2;
        public const byte Dock = 3;
        public const byte Arena = 4;
        public const byte Offshore = 5;
        public const byte RuinTownCenter = 6;
        public const byte RuinBlockLarge = 7;
        public const byte RuinBlockMedium = 8;
        public const byte RuinBlockSmall = 9;
        public const byte StoneArchBridge = 10;
        public const byte UrbanViaduct = 11;
        public const byte UrbanGantryCrane = 12;
        public const byte UrbanPipeBridge = 13;
    }

    /// <summary>英雄级结构与伴生垂藤/河岸断坎/圆石原型编号（对应独立间接桶 26..33）。</summary>
    public static class TerrainHeroArchetypeV6
    {
        public const ushort StoneArchBridge = 0;   // 桶 26
        public const ushort EarthRiverBank = 1;    // 桶 27
        public const ushort UrbanViaductSpan = 2;  // 桶 28
        public const ushort UrbanGantryCrane = 3;  // 桶 29
        public const ushort UrbanPipeBridge = 4;   // 桶 30
        public const ushort UrbanOvergrowthA = 5;  // 桶 31
        public const ushort UrbanOvergrowthB = 6;  // 桶 32
        public const ushort RiverBoulder = 7;      // 桶 33
        public const int Count = 8;
    }

    /// <summary>自然风化岩石/岩脊原型编号（复用桶 0..6 槽位，对应 AuxMeta 低 16 位）。</summary>
    public static class TerrainTrimArchetypeV6
    {
        public const ushort StraightLow4m = 0;   // 0: 宽大层理砂岩岩脊 (4.5x2.4x2.6m)
        public const ushort StraightHigh4m = 1;  // 1: 高耸侵蚀岩柱 (4.2x2.6x4.0m)
        public const ushort CornerOut4m = 2;     // 2: 锐角风化楔岩 (3.4x3.0x2.5m)
        public const ushort CornerIn4m = 3;      // 3: 低矮平展岩板 (3.8x3.2x1.6m)
        public const ushort End2m = 4;           // 4: 倾斜层理碎岩 (2.6x2.2x2.0m)
        public const ushort TJunction4m = 5;     // 5: 三联乱石簇 (4.4x3.6x2.4m)
        public const ushort Boulder01 = 6;       // 6: 圆润风化巨石 (2.2x1.9x1.4m)
        public const int Count = 7;
    }

    /// <summary>贴地印花 4x2 图集格编号（对应 AuxMeta 低 16 位，0..7）。</summary>
    public static class TerrainDecalArchetypeV6
    {
        public const ushort TireRutStraight = 0;
        public const ushort TireRutCurve = 1;
        public const ushort ConcreteCrack = 2;
        public const ushort CliffSandDrift = 3;
        public const ushort FlatPebbles = 4;
        public const ushort ScorchSoot = 5;
        public const ushort JungleMudMoss = 6;
        public const ushort RuinBrickEdge = 7;
        public const int Count = 8;
    }

    /// <summary>生态与崖脚散点原型编号（对应 AuxMeta 低 16 位，0..7）。</summary>
    public static class TerrainScatterArchetypeV6
    {
        public const ushort IronSheet = 0;
        public const ushort WoodFrame = 1;
        public const ushort BarrelCrate = 2;
        public const ushort TiltedLamp = 3;
        public const ushort DryScrub = 4;
        public const ushort JungleVine = 5;
        public const ushort JungleShrub = 6;
        public const ushort JungleTree = 7;
        public const int Count = 8;
    }

    /// <summary>草海与河岸芦苇原型编号（独立间接桶 20..21，对应 AuxMeta 低 16 位）。</summary>
    public static class TerrainGrassArchetypeV6
    {
        public const ushort MeadowGrassPatch = 0;
        public const ushort ShoreReeds = 1;
        public const int Count = 2;
    }

    /// <summary>《突袭4》线性战地套件与半埋残骸原型编号（独立间接桶 22..25，对应 AuxMeta 低 16 位）。</summary>
    public static class TerrainLinearArchetypeV6
    {
        public const ushort RoadBarrier = 0;
        public const ushort StoneWall = 1;
        public const ushort SandbagFence = 2;
        public const ushort BattleWreck = 3;
        public const int Count = 4;
    }

    /// <summary>
    /// 32B TerrainPropInstance 统一编码助手（与 PlanetPropIndirectV6 / PlanetDecalV6 Shader 严格对齐）：
    /// - VisualPack: low8=biomeId(0..15) | bits8..15=variant | bits16..23=wearSeed | bits24..31=fogFlags
    /// - AuxMeta:    low16=archetypeId   | bits16..23=lod    | bits24..31=propKindFlags
    /// </summary>
    public static class TerrainPropPackV6
    {
        public const byte KindFlagScatter = 0;
        public const byte KindFlagTrim = 1;
        public const byte KindFlagDecal = 2;
        public const byte KindFlagLandmark = 3;
        public const byte KindFlagGrass = 4;
        public const byte KindFlagLinear = 5;
        public const byte KindFlagHero = 6;

        public static uint PackVisual(byte biomeId, byte variant, byte wearSeed, byte fogFlags = 255)
        {
            return (uint)(biomeId & 0x0F)
                   | ((uint)variant << 8)
                   | ((uint)wearSeed << 16)
                   | ((uint)fogFlags << 24);
        }

        public static uint PackAux(ushort archetypeId, byte lod, byte flags = 0)
        {
            return (uint)archetypeId
                   | ((uint)lod << 16)
                   | ((uint)flags << 24);
        }

        public static uint PackScaleXY(float sx, float sy)
        {
            ushort hx = (ushort)Unity.Mathematics.math.f32tof16(sx);
            ushort hy = (ushort)Unity.Mathematics.math.f32tof16(sy);
            return (uint)hx | ((uint)hy << 16);
        }

        public static uint PackScaleZSliceFlags(float sz, int sliceIndex, uint flags6 = 0u)
        {
            ushort hz = (ushort)Unity.Mathematics.math.f32tof16(sz);
            uint hi16 = (uint)(sliceIndex & 0x3FF) | ((flags6 & 0x3Fu) << 10);
            return (uint)hz | (hi16 << 16);
        }

        public static uint PackSmallest3(Unity.Mathematics.quaternion q)
        {
            Unity.Mathematics.float4 v = q.value;
            Unity.Mathematics.float4 a = Unity.Mathematics.math.abs(v);
            int maxIdx = 0;
            float maxVal = a.x;
            if (a.y > maxVal) { maxVal = a.y; maxIdx = 1; }
            if (a.z > maxVal) { maxVal = a.z; maxIdx = 2; }
            if (a.w > maxVal) { maxIdx = 3; }

            float sign = (maxIdx == 0 ? v.x : maxIdx == 1 ? v.y : maxIdx == 2 ? v.z : v.w) < 0f ? -1f : 1f;
            Unity.Mathematics.float3 c;
            if (maxIdx == 0) c = new Unity.Mathematics.float3(v.y, v.z, v.w) * sign;
            else if (maxIdx == 1) c = new Unity.Mathematics.float3(v.x, v.z, v.w) * sign;
            else if (maxIdx == 2) c = new Unity.Mathematics.float3(v.x, v.y, v.w) * sign;
            else c = new Unity.Mathematics.float3(v.x, v.y, v.z) * sign;

            const float invSqrt2 = 1.41421356f;
            uint ix = (uint)Unity.Mathematics.math.clamp((int)Unity.Mathematics.math.round((c.x * invSqrt2 * 0.5f + 0.5f) * 1023f), 0, 1023);
            uint iy = (uint)Unity.Mathematics.math.clamp((int)Unity.Mathematics.math.round((c.y * invSqrt2 * 0.5f + 0.5f) * 1023f), 0, 1023);
            uint iz = (uint)Unity.Mathematics.math.clamp((int)Unity.Mathematics.math.round((c.z * invSqrt2 * 0.5f + 0.5f) * 1023f), 0, 1023);
            return ((uint)maxIdx << 30) | (ix << 20) | (iy << 10) | iz;
        }
    }

    /// <summary>单格 4B 语义数据包（不入存档，读档由 WorldIdentity + ChunkDiffs 确定性复算）。</summary>
    [StructLayout(LayoutKind.Sequential, Size = 4)]
    public struct ChunkSemanticCell
    {
        /// <summary>生态编号（单星 0..15）。</summary>
        public byte BiomeId;

        /// <summary>高 3 位 = 阶层 (0..7)，低 5 位 = 微起伏或 ramp(15) 线性坡度步进 (0..31)。</summary>
        public byte HeightTierAndRelief;

        /// <summary>高 4 位 = Marching Squares 4 邻边掩码 (0..15)，低 4 位 = 边界过渡权重 (0..15)。</summary>
        public byte EdgeMask;

        /// <summary>战术与散点避让标志位。</summary>
        public byte TacticalFlags;
    }

    /// <summary>战术语义标志位（对应 ChunkSemanticCell.TacticalFlags）。</summary>
    public static class TacticalFlagBits
    {
        public const byte None = 0;
        public const byte MainCorridor = 1 << 0;
        public const byte ArenaFloor = 1 << 1;
        public const byte Chokepoint = 1 << 2;
        public const byte HighGround = 1 << 3;
        public const byte CoverEdge = 1 << 4;
        public const byte HazardZone = 1 << 5;
        public const byte LandmarkFootprint = 1 << 6;
        public const byte NoPropScatter = 1 << 7;
    }

    /// <summary>
    /// GPU 间接实例化数据（严格纯 4B 对齐 32B，HLSL uint4x2 映射，严禁使用 half3 防止跨平台步长错位）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    public struct TerrainPropInstance
    {
        public Unity.Mathematics.float3 PositionWS; // 12B
        public uint RotQuatPacked;                  //  4B: smallest-3 (2b max index + 3x10b)
        public uint ScaleXY_F16x2;                  //  4B: f16 scaleX | (f16 scaleY << 16)
        public uint ScaleZ_SliceFlags;              //  4B: low16 = f16 scaleZ | high16 = (slice10b | flags6b)
        public uint VisualPack;                     //  4B: RGB565 / palette4b / wear4b / haz4b / dis4b
        public uint AuxMeta;                        //  4B: u16 archetypeId | u8 lodBias | u8 reserved
    }

    public enum GenStage : byte
    {
        Macro = 0,
        Meso = 1,
        Micro = 2,
    }

    public enum GenPassOp : byte
    {
        OceanSector = 1,
        TerritoryVoronoi = 2,
        RiverWatershed = 3,
        RoadSpine = 4,
        AnchorStamp = 5,
        FbmElevation = 6,
        BiomeGrammar = 7,
        TacticalArena = 8,
        MorphClean = 9,
        EdgeSemantic = 10,
        ResourceCluster = 11,
    }

    [Flags]
    public enum WriteProtectMask : byte
    {
        None = 0,
        ProtectStart = 1 << 0,
        ProtectRoad = 1 << 1,
        ProtectAnchorCore = 1 << 2,
        ProtectWaterSpine = 1 << 3,
    }

    public enum MacroZoneKind : byte
    {
        StartProtect = 0,
        Territory = 1,
        HazardBand = 2,
        WhiteTideReserve = 3, // 生成期防剧透：仅占位防重叠，绝不产出 BiomeId=5
        OceanSector = 4,
        RiverChannel = 5,
        RoadCorridor = 6,
        FordCrossing = 7,
        ArenaSite = 8,
        LandmarkPad = 9,
        LakeBasin = 10,
        FlattenCorridor = 11, // L1 修复注入的 6 格连通走廊
        RuinTownBounds = 13,    // 三档废墟城镇边界与内部主街/广场语法
        NaturalBiomePatch = 14, // 自然生态斑块（丛林 Biome 8 / 温带河谷 Biome 9 / 荒漠 Biome 6）
    }

    /// <summary>数据驱动 Pass 描述（从 Luban fg.TbGenPass 编译为 blittable 数组）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GenPassDesc
    {
        public int Order;
        public GenStage Stage;
        public GenPassOp Op;
        public byte Enabled;
        public WriteProtectMask ProtectMask;
        public uint Salt;
        public int P0;
        public int P1;
        public int P2;
        public int P3;
    }

    /// <summary>生态中观规则（从 Luban fg.TbBiome 编译为 blittable 数组）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BiomeRuleBlittable
    {
        public byte BiomeId;
        public byte ArenaTemplateId;
        public byte RoadStyle;
        public byte RuntimeActivationOnly; // 1 = 白潮等仅事件激活生态（FGR-GEN-041）
        public short HeightBaseQ8;
        public short HeightAmpQ8;
        public short TerraceStepQ8;
        public int MacroFreqQ;
        public int MesoFreqQ;
        public ushort CliffRatioPermille;
        public ushort LowCliffRatioPermille;
        public ushort WaterRatioPermille;
        public ushort RuinMeltablePermille;
        public byte CoverClusterDensity;
        public byte HazardWeight;
    }

    /// <summary>约束规则描述（从 Luban fg.TbGenConstraint 编译）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ConstraintRuleBlittable
    {
        public byte RuleIndex; // 1..10
        public byte Enabled;
        public byte RepairTier; // 1=Carve, 2=Reroll, 3=Fallback
        public byte MaxAttempts;
        public int MinValue;
    }

    /// <summary>星球级生成输入包。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlanetGenConfigBlittable
    {
        public uint WorldSeed;
        public uint PlanetSalt;
        public int GenVersion;
        public int PipelineSalt;
        public int CoordLimit;
        public int OceanMinDeg;
        public int OceanMaxDeg;
        public int SeaLevelQ8;
        public int GravityQ16;
        public int CoreX;
        public int CoreY;
        public byte StartGuaranteeEnabled; // 1=启用五级起始保证，0=沙盒关闭
        public byte HasOcean;              // 1=启用 FG18 外海与 R200 船坞保证
        public byte DefaultBiomeId;
        public byte FringeBiomeId;
        public byte OceanBiomeId;
    }

    /// <summary>Macro 层区域/走廊/河道/保护区基元（在 4x4 Chunk 空间桶中按索引查询）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MacroZoneV6
    {
        public MacroZoneKind Kind;
        public byte BiomeId;
        public byte HazardLevel;
        public byte Priority;
        public int Ax;
        public int Ay;
        public int Bx;
        public int By;
        public int Radius;
        public int OuterRadius;
        public int MinX;
        public int MinY;
        public int MaxX;
        public int MaxY;
        public uint SubSeed;
        public float TargetHeight; // 城镇/建筑基底/竞技场连续平滑目标高程（米）
    }

    /// <summary>连续自然地形单点采样结果（Sim / Mesh / Detail / Viewer 唯一真源契约）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ContinuousTerrainSample
    {
        public float Height;                     // 连续地表高程（米，WaterLevelY = -0.45f）
        public Unity.Mathematics.float3 Normal;  // 连续光滑地表法线（世界空间）
        public float Slope;                      // 1 - Normal.y（直接对齐 PlanetGroundV6 坡度混合权重）
        public float SlopeGrade;                 // |grad H| = rise/run（0.176=10°, 0.42=22.8° 岩石门槛）
        public float Erosion;                    // 解析水力侵蚀沟壑强度 [0..1]
        public float WaterDepth;                 // >0 水下深度（WaterLevelY - Height），<=0 水面之上
        public float RoadMask;                   // [0..1] 弯曲道路覆盖权重（>0.5 为路面）
        public Unity.Mathematics.float2 RoadTangent; // 单位道路切线方向 (dx, dz)，驱动 0-360° 车辙贴合
        public float FlatPadMask;                // [0..1] 核心/建筑地基/竞技场平滑压平权重
        public byte DominantBiome;               // 主导生态编号 (0..15，生成期绝不产出 5)
        public byte HazardLevel;                 // 危害等级 (0..3)
        public byte IsOcean;                     // 1=外海扇区
    }

    /// <summary>地标锚点槽位统一契约（Sim 产出只读数据，不入存档，表现层按 YooAsset/白盒替换）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlannedLandmarkSlot
    {
        public int SlotId;
        public byte Category; // 0=Core, 1=FactionEntry, 2=InteriorGate, 3=Dock, 4=Arena, 5=Offshore, 6=RuinTownCenter, 7..9=RuinBlock(L/M/S)
        public byte BiomeId;
        public byte FactionId;
        public byte Rotation90;
        public int OriginX;
        public int OriginY;
        public int FootprintW;
        public int FootprintH;
        public int FootprintRadius;
        public int BlendWidth;
        public uint SeedHash;
        public byte FallbackWhiteboxKind;
        public short ParentTownId;     // -1=非城镇地标, 0..15=所属废墟城镇编号
        public byte ArchetypeVariant;  // 废墟印章原型编号（0..3 起步 4 组 / 0..10 全星球）
        public byte ElevationTier;     // 所在阶梯高程层（兼容旧逻辑，连续高度请取 GroundY）
        public byte BiomeOverlayId;    // 表现层生态变装覆层（如 6=荒漠沾沙, 8=丛林青苔藤蔓, 9=温带湿苔）
        public float YawDegrees;       // 任意连续朝向（0..360°，沿街切线 ±12°，视觉实例与圆形碰撞同步旋转）
        public float GroundY;          // 建筑地基连续世界高程（米）
    }

    /// <summary>运行时生态覆写区（用于 FGR-GEN-041 第三幕白潮着陆激活等事件）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BiomeOverrideZone
    {
        public byte BiomeId;
        public byte Active;
        public int CenterX;
        public int CenterY;
        public int Radius;
    }

    /// <summary>起始区五级保证校验结果。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StartGuaranteeReport
    {
        public byte Level1_R12Clean;
        public byte Level2_R24CoreResources;
        public byte Level3_R64RareNoCamp;
        public byte Level4_R128Oil;
        public byte Level5_R200DockToOcean;
        public int DockX;
        public int DockY;

        public bool AllPassed(bool requireOcean) =>
            Level1_R12Clean == 1 &&
            Level2_R24CoreResources == 1 &&
            Level3_R64RareNoCamp == 1 &&
            Level4_R128Oil == 1 &&
            (!requireOcean || Level5_R200DockToOcean == 1);
    }

    /// <summary>Macro 规划诊断汇总（供 50 种子 CI 与编辑器热力图验证）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MacroPlanSummary
    {
        public int ZoneCount;
        public int LandmarkCount;
        public int BucketCount;
        public int FactionCount;
        public int MinFactionAngleDeg;
        public int L1CarveCount;
        public int L2RerollCount;
        public int L3FallbackCount;
        public byte ReachabilityPassed;
        public byte NonOverlapPassed;
        public byte HomeClearPassed;
        public StartGuaranteeReport StartReport;
        public float ElapsedMs;
    }

    /// <summary>
    /// 高度编解码唯一纯函数（由 JobBuildTerrainMeshV6 与 TerrainV6Raycast DDA 共用）。
    /// </summary>
    public static class TerrainV6Height
    {
        public const int TierDeepWater = 0;
        public const int TierShallowWater = 1;
        public const int TierBase0 = 2;
        public const int TierPlateau1 = 3;
        public const int TierHighCliff = 4;

        public static float TierBaseMeters(int tier, float tierStepM = TerrainV6Const.DefaultTierStepMeters)
        {
            switch (tier)
            {
                case TierDeepWater: return -3.6f;
                case TierShallowWater: return -1.6f;
                case TierBase0: return 0.0f;
                case TierPlateau1: return 2.0f;
                case TierHighCliff: return 5.0f;
                default: return (tier - TierBase0) * tierStepM;
            }
        }

        /// <summary>将低 5 位量化为 3 档平坦沉积岩台面（0/1/2 -> 0.2 / 0.5333 / 0.8667）。</summary>
        public static float Quant3Plateau(int low5)
        {
            if (low5 < 11) return 0.2f;             // 1.5 + 0.2 * 1.5 = 1.8m
            if (low5 < 22) return 0.8f / 1.5f;      // 1.5 + 0.8       = 2.3m
            return 1.3f / 1.5f;                     // 1.5 + 1.3       = 2.8m
        }

        /// <summary>将低 5 位量化为 3 档高崖台面（0/1/2 -> 5.2 / 6.0 / 6.8m）。</summary>
        public static float Quant3HighCliff(int low5)
        {
            if (low5 < 11) return 0.1f;             // 5.0 + 0.1 * 2.0 = 5.2m
            if (low5 < 22) return 0.5f;             // 5.0 + 0.5 * 2.0 = 6.0m
            return 0.9f;                            // 5.0 + 0.9 * 2.0 = 6.8m
        }

        /// <summary>返回单格断崖阶梯层（0=平地/水域/道路, 1=一层台地/低崖 1.5~3.0m, 2=边界高崖 5.0~7.0m）。</summary>
        public static byte GetCliffLayer(byte terrainCode, byte heightTierAndRelief)
        {
            int tier = (heightTierAndRelief >> 5) & 0x7;
            if (terrainCode == TerrainCodeV6.Cliff)
            {
                return (byte)(tier >= TierHighCliff ? 2 : 1);
            }
            if (terrainCode == TerrainCodeV6.LowCliff)
            {
                return 1;
            }
            if (terrainCode != TerrainCodeV6.Ramp && terrainCode != TerrainCodeV6.Water && terrainCode != TerrainCodeV6.DeepWater && tier >= TierPlateau1)
            {
                return 1;
            }
            return 0;
        }

        public static byte EncodeHeightByte(int tier, int low5)
        {
            int t = tier < 0 ? 0 : (tier > 7 ? 7 : tier);
            int l = low5 < 0 ? 0 : (low5 > 31 ? 31 : low5);
            return (byte)((t << 5) | l);
        }

        public static byte EncodeRampByte(int lowTier, int step0To31)
        {
            return EncodeHeightByte(lowTier, step0To31);
        }

        /// <summary>
        /// 解码单格高程（米）：
        /// - Ramp(15): 低 5 位线性插值至上一阶层（6.25cm 步进，step=16 -> 1.03125m）；
        /// - TierBase0 平地严格返回 0f（绝不 >0 护建筑底座与传送带）；
        /// - LowCliff(14) 与 Cliff(6)+TierPlateau1 消除双重叠加 Bug，统一输出分层台地 1.8/2.3/2.8m；
        /// - Cliff(6)+TierHighCliff 输出边界高崖 5.2/6.0/6.8m。
        /// </summary>
        public static float DecodeCellHeight(byte terrainCode, byte heightTierAndRelief, float tierStepM = TerrainV6Const.DefaultTierStepMeters)
        {
            int tier = (heightTierAndRelief >> 5) & 0x7;
            int low5 = heightTierAndRelief & 0x1F;
            float baseH = TierBaseMeters(tier, tierStepM);
            if (terrainCode == TerrainCodeV6.Ramp)
            {
                return baseH + ((low5 + 0.5f) / 32.0f) * tierStepM;
            }
            if (terrainCode == TerrainCodeV6.Cliff)
            {
                if (tier >= TierHighCliff)
                {
                    return 5.0f + Quant3HighCliff(low5) * 2.0f;
                }
                return 1.5f + Quant3Plateau(low5) * 1.5f;
            }
            if (terrainCode == TerrainCodeV6.LowCliff)
            {
                return 1.5f + Quant3Plateau(low5) * 1.5f;
            }
            if (terrainCode == TerrainCodeV6.CoverWall)
            {
                return baseH + 1.15f;
            }
            if (tier == TierBase0)
            {
                return 0.0f;
            }
            if (tier == TierShallowWater || tier == TierDeepWater)
            {
                return baseH - (low5 / 31.0f) * 0.08f;
            }
            return baseH;
        }
    }

    /// <summary>静态 0..18 码表元信息（对齐 fg.TbGridTerrain 与 fg.TbPlanetTerrainPalette）。</summary>
    public static class TerrainV6NavMeta
    {
        public static bool IsBuildable(byte code)
        {
            switch (code)
            {
                case TerrainCodeV6.Buildable:
                case TerrainCodeV6.Oil:
                case TerrainCodeV6.OreMetal:
                case TerrainCodeV6.OreRare:
                case TerrainCodeV6.Ruin:
                case TerrainCodeV6.Scorched:
                case TerrainCodeV6.Glazed:
                case TerrainCodeV6.Frozen:
                case TerrainCodeV6.Coast:
                case TerrainCodeV6.Road:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsLandWalkable(byte code)
        {
            switch (code)
            {
                case TerrainCodeV6.Cliff:
                case TerrainCodeV6.Water:
                case TerrainCodeV6.Meltpit:
                case TerrainCodeV6.DeepWater:
                case TerrainCodeV6.LowCliff:
                case TerrainCodeV6.CoverWall:
                    return false;
                default:
                    return true;
            }
        }

        public static bool IsMeltable(byte code) => code == TerrainCodeV6.Ruin;

        public static bool IsDestructible(byte code, out byte destroyTo)
        {
            if (code == TerrainCodeV6.CoverWall)
            {
                destroyTo = TerrainCodeV6.Buildable;
                return true;
            }
            if (code == TerrainCodeV6.IceBridge)
            {
                destroyTo = TerrainCodeV6.Water;
                return true;
            }
            destroyTo = code;
            return false;
        }

        /// <summary>返回与 NavConst 8 类别一致的编码（低 8 位阻挡位 + bits 8..11 代价）。</summary>
        public static ushort GetNavCellEncoding(byte code)
        {
            // bit0=Player, bit1=Hostile, bit2=Amphibious, bit3=Climb, bit4=Naval
            const int costShift = 8;
            switch (code)
            {
                case TerrainCodeV6.Cliff:
                case TerrainCodeV6.Meltpit:
                    return (ushort)((1 << costShift) | 0xFF | BinGames.Sim.Nav.NavConst.FlagNaturalObstacle);
                case TerrainCodeV6.DeepWater:
                    // 仅 Naval(bit4=0) + Air 可通，阻挡 0..3
                    return (ushort)((1 << costShift) | 0x0F | BinGames.Sim.Nav.NavConst.FlagNaturalObstacle);
                case TerrainCodeV6.Water:
                    // 阻挡 Player(0)+Hostile(1)，Amphib(2)/Climb(3)/Naval(4) 可通
                    return (ushort)((2 << costShift) | 0x03 | BinGames.Sim.Nav.NavConst.FlagNaturalObstacle);
                case TerrainCodeV6.Coast:
                    return (ushort)((1 << costShift) | 0x00);
                case TerrainCodeV6.AcidMarsh:
                    return (ushort)((3 << costShift) | 0x00);
                case TerrainCodeV6.LowCliff:
                    // 仅 Climb(bit3=0) + Air 可通（自然山体带自然障碍标记）
                    return (ushort)((2 << costShift) | 0x17 | BinGames.Sim.Nav.NavConst.FlagNaturalObstacle);
                case TerrainCodeV6.CoverWall:
                    // 仅 Climb(bit3=0) + Air 可通（半高战术掩体不标自然山体）
                    return (ushort)((2 << costShift) | 0x17);
                case TerrainCodeV6.Ruin:
                    return (ushort)((2 << costShift) | 0x10);
                default:
                    // 陆地平地/矿/道路/坡道/冰桥：阻挡 Naval(bit4)
                    return (ushort)((1 << costShift) | 0x10);
            }
        }
    }
}
