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
        public const float DefaultWaterLevelY = -0.48f;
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
    }

    /// <summary>地标锚点槽位统一契约（Sim 产出只读数据，表现层按 YooAsset/白盒替换）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlannedLandmarkSlot
    {
        public int SlotId;
        public byte Category; // 0=Core, 1=FactionEntry, 2=InteriorGate, 3=Dock, 4=Arena, 5=Offshore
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
                case TierPlateau1: return 2.2f;
                case TierHighCliff: return 6.5f;
                default: return (tier - TierBase0) * tierStepM;
            }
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
        /// 解码单格高程（米）：当 terrainCode == ramp(15) 时，低 5 位 r in [0..31] 精确插值至上一阶层（6.25cm 步进）。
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
                // 连绵山脊峰峦 6.5m ~ 15.5m
                return TierBaseMeters(TierHighCliff, tierStepM) + (low5 / 31.0f) * 9.0f;
            }
            if (terrainCode == TerrainCodeV6.LowCliff)
            {
                return baseH + 2.0f + (low5 / 31.0f) * 1.2f;
            }
            if (terrainCode == TerrainCodeV6.CoverWall)
            {
                return baseH + 1.15f;
            }
            // 普通平地微起伏仅向 [-0.08m, 0] 压低，绝不高于 y=0，确保建筑底座、传送带与建造格线不穿模
            return baseH - (low5 / 31.0f) * 0.08f;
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
