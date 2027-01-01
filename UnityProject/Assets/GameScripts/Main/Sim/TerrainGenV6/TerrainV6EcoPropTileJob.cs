// TerrainV6EcoPropTileJob — Burst-compiled 32x32m world-aligned ecological static prop tile generator.
// Emits:
// - 4 natural temperate tree species (Oak, Birch, Willow, Pine) + old-growth deadwood (Snag, NurseLog, Stump)
// - 4 concave outer-bend cut-bank modules (Straight6m, CurveOut6m, End3m, SlumpFan)
// - 4 scree & graded river cobble clusters (ScreeA/B on bare stress & talus, CobbleCoarse/Fine on gravel bars)
// Zero edits to TerrainV6WorldPresenter.cs / TerrainV6ChunkRenderer.cs; 100% cross-tile deterministic.

using System;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    public static class TerrainV6EcoPropConst
    {
        public const float TileSizeM = 32.0f;
        public const int CapTreeSpeciesPerTile = 48;
        public const int CapDiverseTreePerTile = 32;
        public const int CapDeadwoodPerTile = 16;
        public const int CapCutbankPerTile = 32;
        public const int CapRockClusterPerTile = 96;
        public const int CapShrubPerTile = 96;
        public const int CapVinePerTile = 72;
        public const int CapCragPerTile = 24;
        public const int CapStoryPropPerTile = 16;
        public const int CapBasaltHexPerTile = 24;
        public const int CapQuartzPerTile = 24;
        public const int CapIceCliffPerTile = 24;
        public const int CapIciclePerTile = 16;
        public const int CapCommTowerPerTile = 4;
        public const int CapBrokenViaductPerTile = 8;
        public const int CapMegapipePerTile = 8;
        public const int CapSiloBasePerTile = 4;
        public const int CapShaleOutcropPerTile = 24;
        public const int CapSulfurVentPerTile = 12;
        public const int CountSlots = 44;

        /// <summary>
        /// 单源生态道具实体碰撞圆半径参数（供 AOT TerrainV6StaticObstacleBaker 与 TerrainV6EcoPropStreamer 共用，避免双重常量漂移）。
        /// 复合山体岩块（Slots 22..24, 39..43）已对齐视觉底座 coreFootR（baseR=3.2f, minR=2.2f, maxR=8.5f）。
        /// </summary>
        public static float GetSolidRadiusForSlot(int slot, out float minR, out float maxR)
        {
            // 0..3: 4 温带树种（树干半径）
            if (slot <= 3) { minR = 0.25f; maxR = 1.25f; return 0.38f; }
            // 4..6: 死木（枯立木/倒木/树桩）
            if (slot == 4) { minR = 0.22f; maxR = 1.1f; return 0.35f; }
            if (slot == 5) { minR = 0.45f; maxR = 1.8f; return 0.85f; }
            if (slot == 6) { minR = 0.28f; maxR = 1.1f; return 0.42f; }
            // 7..10: 内凹河岸断层
            if (slot <= 10) { minR = 0.6f; maxR = 3.0f; return 1.15f; }
            // 11..14: 碎石/卵石簇（可通行装饰）
            if (slot <= 14) { minR = 0f; maxR = 0f; return 0f; }
            // 15..18: 4 多样树形（树干半径）
            if (slot <= 18) { minR = 0.24f; maxR = 1.2f; return 0.36f; }
            // 19..21: 灌木与悬垂藤蔓（可通行装饰）
            if (slot <= 21) { minR = 0f; maxR = 0f; return 0f; }
            // 22..24: 复合山体岩块（对齐视觉底座 coreFootR）
            if (slot <= 24) { minR = 2.2f; maxR = 8.5f; return 3.2f; }
            // 25..28: 故事引导点缀（栅栏/石墙/路标/桥墩）
            if (slot == 25) { minR = 0.35f; maxR = 1.4f; return 0.65f; }
            if (slot == 26) { minR = 0.45f; maxR = 1.8f; return 0.85f; }
            if (slot == 27) { minR = 0.18f; maxR = 0.55f; return 0.25f; }
            if (slot == 28) { minR = 0.25f; maxR = 0.75f; return 0.35f; }
            // 29..38: 专属生态结构套件
            switch (slot)
            {
                case 29: minR = 0.8f; maxR = 4.2f; return 1.6f;  // 玄武岩六棱柱
                case 30: minR = 0.6f; maxR = 3.2f; return 1.1f;  // 石英晶簇
                case 31: minR = 1.1f; maxR = 5.5f; return 2.2f;  // 蓝冰断崖
                case 32: minR = 0.6f; maxR = 3.2f; return 1.2f;  // 冰瀑
                case 33: minR = 0.8f; maxR = 3.5f; return 1.4f;  // 倾倒通信塔
                case 34: minR = 1.2f; maxR = 6.0f; return 2.4f;  // 断桥
                case 35: minR = 0.9f; maxR = 4.5f; return 1.8f;  // 荒漠巨管
                case 36: minR = 1.3f; maxR = 6.0f; return 2.6f;  // 圆形基座
                case 37: minR = 0.7f; maxR = 3.8f; return 1.4f;  // 页岩露头
                case 38: minR = 0.6f; maxR = 3.2f; return 1.2f;  // 硫磺喷气锥
            }
            // 39..43: 5 新复合山体岩块（对齐视觉底座 coreFootR）
            if (slot <= 43) { minR = 2.2f; maxR = 8.5f; return 3.2f; }
            minR = 0f; maxR = 0f; return 0f;
        }
    }

    /// <summary>
    /// AOT 侧可复用单瓦片生态道具原生暂存区（由 HotFix 流式器持有一个实例并随 Dispose 释放，彻底遵守 HotFix 零原生容器铁律）。
    /// </summary>
    public sealed class TerrainV6EcoPropScratch : IDisposable
    {
        internal NativeArray<TerrainPropInstance> Oak;
        internal NativeArray<TerrainPropInstance> Birch;
        internal NativeArray<TerrainPropInstance> Willow;
        internal NativeArray<TerrainPropInstance> Pine;
        internal NativeArray<TerrainPropInstance> DeadSnag;
        internal NativeArray<TerrainPropInstance> NurseLog;
        internal NativeArray<TerrainPropInstance> Stump;
        internal NativeArray<TerrainPropInstance> CutbankStraight;
        internal NativeArray<TerrainPropInstance> CutbankCurveOut;
        internal NativeArray<TerrainPropInstance> CutbankEnd;
        internal NativeArray<TerrainPropInstance> CutbankSlumpFan;
        internal NativeArray<TerrainPropInstance> ScreeA;
        internal NativeArray<TerrainPropInstance> ScreeB;
        internal NativeArray<TerrainPropInstance> CobbleCoarse;
        internal NativeArray<TerrainPropInstance> CobbleFine;
        internal NativeArray<TerrainPropInstance> TreeUmbrella;
        internal NativeArray<TerrainPropInstance> TreeSlenderTall;
        internal NativeArray<TerrainPropInstance> TreeBlossom;
        internal NativeArray<TerrainPropInstance> TreeHalfDead;
        internal NativeArray<TerrainPropInstance> ShrubLush;
        internal NativeArray<TerrainPropInstance> ShrubDry;
        internal NativeArray<TerrainPropInstance> VineHanging;
        internal NativeArray<TerrainPropInstance> CragPeakA;
        internal NativeArray<TerrainPropInstance> CragPeakB;
        internal NativeArray<TerrainPropInstance> CragRidgeSpur;
        internal NativeArray<TerrainPropInstance> StoryWoodFence;
        internal NativeArray<TerrainPropInstance> StoryStoneWall;
        internal NativeArray<TerrainPropInstance> StorySignpost;
        internal NativeArray<TerrainPropInstance> StoryBridgeBollard;
        internal NativeArray<TerrainPropInstance> BasaltHexCluster;
        internal NativeArray<TerrainPropInstance> QuartzCrystalCluster;
        internal NativeArray<TerrainPropInstance> IceCliffWall;
        internal NativeArray<TerrainPropInstance> IcicleCascade;
        internal NativeArray<TerrainPropInstance> TiltedCommTower;
        internal NativeArray<TerrainPropInstance> BrokenViaductSpan;
        internal NativeArray<TerrainPropInstance> DesertMegapipeSpan;
        internal NativeArray<TerrainPropInstance> DesertSiloBase;
        internal NativeArray<TerrainPropInstance> ShaleOutcrop;
        internal NativeArray<TerrainPropInstance> SulfurVentCone;
        internal NativeArray<TerrainPropInstance> CragSteppedTerrace;
        internal NativeArray<TerrainPropInstance> CragTiltedSlab;
        internal NativeArray<TerrainPropInstance> CragTwinSpire;
        internal NativeArray<TerrainPropInstance> CragErodedPillar;
        internal NativeArray<TerrainPropInstance> CragFracturedButtress;
        internal NativeArray<int> Counts;

        public TerrainV6EcoPropScratch()
        {
            Oak = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapTreeSpeciesPerTile, Allocator.Persistent);
            Birch = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapTreeSpeciesPerTile, Allocator.Persistent);
            Willow = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapTreeSpeciesPerTile, Allocator.Persistent);
            Pine = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapTreeSpeciesPerTile, Allocator.Persistent);
            DeadSnag = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDeadwoodPerTile, Allocator.Persistent);
            NurseLog = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDeadwoodPerTile, Allocator.Persistent);
            Stump = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDeadwoodPerTile, Allocator.Persistent);
            CutbankStraight = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCutbankPerTile, Allocator.Persistent);
            CutbankCurveOut = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCutbankPerTile, Allocator.Persistent);
            CutbankEnd = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCutbankPerTile, Allocator.Persistent);
            CutbankSlumpFan = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCutbankPerTile, Allocator.Persistent);
            ScreeA = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapRockClusterPerTile, Allocator.Persistent);
            ScreeB = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapRockClusterPerTile, Allocator.Persistent);
            CobbleCoarse = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapRockClusterPerTile, Allocator.Persistent);
            CobbleFine = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapRockClusterPerTile, Allocator.Persistent);
            TreeUmbrella = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDiverseTreePerTile, Allocator.Persistent);
            TreeSlenderTall = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDiverseTreePerTile, Allocator.Persistent);
            TreeBlossom = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDiverseTreePerTile, Allocator.Persistent);
            TreeHalfDead = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapDiverseTreePerTile, Allocator.Persistent);
            ShrubLush = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapShrubPerTile, Allocator.Persistent);
            ShrubDry = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapShrubPerTile, Allocator.Persistent);
            VineHanging = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapVinePerTile, Allocator.Persistent);
            CragPeakA = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            CragPeakB = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            CragRidgeSpur = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            StoryWoodFence = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapStoryPropPerTile, Allocator.Persistent);
            StoryStoneWall = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapStoryPropPerTile, Allocator.Persistent);
            StorySignpost = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapStoryPropPerTile, Allocator.Persistent);
            StoryBridgeBollard = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapStoryPropPerTile, Allocator.Persistent);
            BasaltHexCluster = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapBasaltHexPerTile, Allocator.Persistent);
            QuartzCrystalCluster = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapQuartzPerTile, Allocator.Persistent);
            IceCliffWall = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapIceCliffPerTile, Allocator.Persistent);
            IcicleCascade = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapIciclePerTile, Allocator.Persistent);
            TiltedCommTower = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCommTowerPerTile, Allocator.Persistent);
            BrokenViaductSpan = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapBrokenViaductPerTile, Allocator.Persistent);
            DesertMegapipeSpan = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapMegapipePerTile, Allocator.Persistent);
            DesertSiloBase = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapSiloBasePerTile, Allocator.Persistent);
            ShaleOutcrop = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapShaleOutcropPerTile, Allocator.Persistent);
            SulfurVentCone = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapSulfurVentPerTile, Allocator.Persistent);
            CragSteppedTerrace = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            CragTiltedSlab = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            CragTwinSpire = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            CragErodedPillar = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            CragFracturedButtress = new NativeArray<TerrainPropInstance>(TerrainV6EcoPropConst.CapCragPerTile, Allocator.Persistent);
            Counts = new NativeArray<int>(TerrainV6EcoPropConst.CountSlots, Allocator.Persistent);
        }

        internal NativeArray<TerrainPropInstance> GetSlot(int slotIdx)
        {
            switch (slotIdx)
            {
                case 0: return Oak;
                case 1: return Birch;
                case 2: return Willow;
                case 3: return Pine;
                case 4: return DeadSnag;
                case 5: return NurseLog;
                case 6: return Stump;
                case 7: return CutbankStraight;
                case 8: return CutbankCurveOut;
                case 9: return CutbankEnd;
                case 10: return CutbankSlumpFan;
                case 11: return ScreeA;
                case 12: return ScreeB;
                case 13: return CobbleCoarse;
                case 14: return CobbleFine;
                case 15: return TreeUmbrella;
                case 16: return TreeSlenderTall;
                case 17: return TreeBlossom;
                case 18: return TreeHalfDead;
                case 19: return ShrubLush;
                case 20: return ShrubDry;
                case 21: return VineHanging;
                case 22: return CragPeakA;
                case 23: return CragPeakB;
                case 24: return CragRidgeSpur;
                case 25: return StoryWoodFence;
                case 26: return StoryStoneWall;
                case 27: return StorySignpost;
                case 28: return StoryBridgeBollard;
                case 29: return BasaltHexCluster;
                case 30: return QuartzCrystalCluster;
                case 31: return IceCliffWall;
                case 32: return IcicleCascade;
                case 33: return TiltedCommTower;
                case 34: return BrokenViaductSpan;
                case 35: return DesertMegapipeSpan;
                case 36: return DesertSiloBase;
                case 37: return ShaleOutcrop;
                case 38: return SulfurVentCone;
                case 39: return CragSteppedTerrace;
                case 40: return CragTiltedSlab;
                case 41: return CragTwinSpire;
                case 42: return CragErodedPillar;
                default: return CragFracturedButtress;
            }
        }

        public void Dispose()
        {
            if (Oak.IsCreated) Oak.Dispose();
            if (Birch.IsCreated) Birch.Dispose();
            if (Willow.IsCreated) Willow.Dispose();
            if (Pine.IsCreated) Pine.Dispose();
            if (DeadSnag.IsCreated) DeadSnag.Dispose();
            if (NurseLog.IsCreated) NurseLog.Dispose();
            if (Stump.IsCreated) Stump.Dispose();
            if (CutbankStraight.IsCreated) CutbankStraight.Dispose();
            if (CutbankCurveOut.IsCreated) CutbankCurveOut.Dispose();
            if (CutbankEnd.IsCreated) CutbankEnd.Dispose();
            if (CutbankSlumpFan.IsCreated) CutbankSlumpFan.Dispose();
            if (ScreeA.IsCreated) ScreeA.Dispose();
            if (ScreeB.IsCreated) ScreeB.Dispose();
            if (CobbleCoarse.IsCreated) CobbleCoarse.Dispose();
            if (CobbleFine.IsCreated) CobbleFine.Dispose();
            if (TreeUmbrella.IsCreated) TreeUmbrella.Dispose();
            if (TreeSlenderTall.IsCreated) TreeSlenderTall.Dispose();
            if (TreeBlossom.IsCreated) TreeBlossom.Dispose();
            if (TreeHalfDead.IsCreated) TreeHalfDead.Dispose();
            if (ShrubLush.IsCreated) ShrubLush.Dispose();
            if (ShrubDry.IsCreated) ShrubDry.Dispose();
            if (VineHanging.IsCreated) VineHanging.Dispose();
            if (CragPeakA.IsCreated) CragPeakA.Dispose();
            if (CragPeakB.IsCreated) CragPeakB.Dispose();
            if (CragRidgeSpur.IsCreated) CragRidgeSpur.Dispose();
            if (StoryWoodFence.IsCreated) StoryWoodFence.Dispose();
            if (StoryStoneWall.IsCreated) StoryStoneWall.Dispose();
            if (StorySignpost.IsCreated) StorySignpost.Dispose();
            if (StoryBridgeBollard.IsCreated) StoryBridgeBollard.Dispose();
            if (BasaltHexCluster.IsCreated) BasaltHexCluster.Dispose();
            if (QuartzCrystalCluster.IsCreated) QuartzCrystalCluster.Dispose();
            if (IceCliffWall.IsCreated) IceCliffWall.Dispose();
            if (IcicleCascade.IsCreated) IcicleCascade.Dispose();
            if (TiltedCommTower.IsCreated) TiltedCommTower.Dispose();
            if (BrokenViaductSpan.IsCreated) BrokenViaductSpan.Dispose();
            if (DesertMegapipeSpan.IsCreated) DesertMegapipeSpan.Dispose();
            if (DesertSiloBase.IsCreated) DesertSiloBase.Dispose();
            if (ShaleOutcrop.IsCreated) ShaleOutcrop.Dispose();
            if (SulfurVentCone.IsCreated) SulfurVentCone.Dispose();
            if (CragSteppedTerrace.IsCreated) CragSteppedTerrace.Dispose();
            if (CragTiltedSlab.IsCreated) CragTiltedSlab.Dispose();
            if (CragTwinSpire.IsCreated) CragTwinSpire.Dispose();
            if (CragErodedPillar.IsCreated) CragErodedPillar.Dispose();
            if (CragFracturedButtress.IsCreated) CragFracturedButtress.Dispose();
            if (Counts.IsCreated) Counts.Dispose();
        }
    }

    /// <summary>
    /// 供 HotFix GameLogic 零原生容器依赖调用的生态道具 AOT Burst 调度门面（严守 HybridCLR 边界）。
    /// </summary>
    public static class TerrainV6EcoPropRunner
    {
        public static void RunTileManaged(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            TerrainV6EcoPropScratch scratch,
            TerrainPropInstance[][] outSlots,
            int[] outCounts)
        {
            if (plan == null || !plan.IsCreated || scratch == null || !scratch.Counts.IsCreated)
            {
                if (outCounts != null)
                {
                    for (int i = 0; i < outCounts.Length; i++) outCounts[i] = 0;
                }
                return;
            }

            RunTile(
                plan,
                in eco,
                originOffset,
                tileX,
                tileZ,
                scratch.Oak,
                scratch.Birch,
                scratch.Willow,
                scratch.Pine,
                scratch.DeadSnag,
                scratch.NurseLog,
                scratch.Stump,
                scratch.CutbankStraight,
                scratch.CutbankCurveOut,
                scratch.CutbankEnd,
                scratch.CutbankSlumpFan,
                scratch.ScreeA,
                scratch.ScreeB,
                scratch.CobbleCoarse,
                scratch.CobbleFine,
                scratch.TreeUmbrella,
                scratch.TreeSlenderTall,
                scratch.TreeBlossom,
                scratch.TreeHalfDead,
                scratch.ShrubLush,
                scratch.ShrubDry,
                scratch.VineHanging,
                scratch.CragPeakA,
                scratch.CragPeakB,
                scratch.CragRidgeSpur,
                scratch.StoryWoodFence,
                scratch.StoryStoneWall,
                scratch.StorySignpost,
                scratch.StoryBridgeBollard,
                scratch.BasaltHexCluster,
                scratch.QuartzCrystalCluster,
                scratch.IceCliffWall,
                scratch.IcicleCascade,
                scratch.TiltedCommTower,
                scratch.BrokenViaductSpan,
                scratch.DesertMegapipeSpan,
                scratch.DesertSiloBase,
                scratch.ShaleOutcrop,
                scratch.SulfurVentCone,
                scratch.CragSteppedTerrace,
                scratch.CragTiltedSlab,
                scratch.CragTwinSpire,
                scratch.CragErodedPillar,
                scratch.CragFracturedButtress,
                scratch.Counts);

            int slotCount = math.min(TerrainV6EcoPropConst.CountSlots, math.min(outSlots.Length, outCounts.Length));
            for (int s = 0; s < slotCount; s++)
            {
                TerrainPropInstance[] dst = outSlots[s];
                if (dst == null)
                {
                    outCounts[s] = 0;
                    continue;
                }
                int len = math.min(scratch.Counts[s], dst.Length);
                outCounts[s] = len;
                if (len > 0)
                {
                    NativeArray<TerrainPropInstance>.Copy(scratch.GetSlot(s), 0, dst, 0, len);
                }
            }
        }

        /// <summary>兼容旧 39 槽调用签名，自动安全丢弃新增 5 个复合山体槽位。</summary>
        public static void RunTile(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            NativeArray<TerrainPropInstance> outOak,
            NativeArray<TerrainPropInstance> outBirch,
            NativeArray<TerrainPropInstance> outWillow,
            NativeArray<TerrainPropInstance> outPine,
            NativeArray<TerrainPropInstance> outDeadSnag,
            NativeArray<TerrainPropInstance> outNurseLog,
            NativeArray<TerrainPropInstance> outStump,
            NativeArray<TerrainPropInstance> outCutbankStraight,
            NativeArray<TerrainPropInstance> outCutbankCurveOut,
            NativeArray<TerrainPropInstance> outCutbankEnd,
            NativeArray<TerrainPropInstance> outCutbankSlumpFan,
            NativeArray<TerrainPropInstance> outScreeA,
            NativeArray<TerrainPropInstance> outScreeB,
            NativeArray<TerrainPropInstance> outCobbleCoarse,
            NativeArray<TerrainPropInstance> outCobbleFine,
            NativeArray<TerrainPropInstance> outTreeUmbrella,
            NativeArray<TerrainPropInstance> outTreeSlenderTall,
            NativeArray<TerrainPropInstance> outTreeBlossom,
            NativeArray<TerrainPropInstance> outTreeHalfDead,
            NativeArray<TerrainPropInstance> outShrubLush,
            NativeArray<TerrainPropInstance> outShrubDry,
            NativeArray<TerrainPropInstance> outVineHanging,
            NativeArray<TerrainPropInstance> outCragPeakA,
            NativeArray<TerrainPropInstance> outCragPeakB,
            NativeArray<TerrainPropInstance> outCragRidgeSpur,
            NativeArray<TerrainPropInstance> outStoryWoodFence,
            NativeArray<TerrainPropInstance> outStoryStoneWall,
            NativeArray<TerrainPropInstance> outStorySignpost,
            NativeArray<TerrainPropInstance> outStoryBridgeBollard,
            NativeArray<TerrainPropInstance> outBasaltHexCluster,
            NativeArray<TerrainPropInstance> outQuartzCrystalCluster,
            NativeArray<TerrainPropInstance> outIceCliffWall,
            NativeArray<TerrainPropInstance> outIcicleCascade,
            NativeArray<TerrainPropInstance> outTiltedCommTower,
            NativeArray<TerrainPropInstance> outBrokenViaductSpan,
            NativeArray<TerrainPropInstance> outDesertMegapipeSpan,
            NativeArray<TerrainPropInstance> outDesertSiloBase,
            NativeArray<TerrainPropInstance> outShaleOutcrop,
            NativeArray<TerrainPropInstance> outSulfurVentCone,
            NativeArray<int> outCounts)
        {
            using var tmpTerrace = new NativeArray<TerrainPropInstance>(1, Allocator.TempJob);
            using var tmpSlab = new NativeArray<TerrainPropInstance>(1, Allocator.TempJob);
            using var tmpTwin = new NativeArray<TerrainPropInstance>(1, Allocator.TempJob);
            using var tmpPillar = new NativeArray<TerrainPropInstance>(1, Allocator.TempJob);
            using var tmpButtress = new NativeArray<TerrainPropInstance>(1, Allocator.TempJob);
            RunTile(
                plan, in eco, originOffset, tileX, tileZ,
                outOak, outBirch, outWillow, outPine, outDeadSnag, outNurseLog, outStump,
                outCutbankStraight, outCutbankCurveOut, outCutbankEnd, outCutbankSlumpFan,
                outScreeA, outScreeB, outCobbleCoarse, outCobbleFine,
                outTreeUmbrella, outTreeSlenderTall, outTreeBlossom, outTreeHalfDead,
                outShrubLush, outShrubDry, outVineHanging,
                outCragPeakA, outCragPeakB, outCragRidgeSpur,
                outStoryWoodFence, outStoryStoneWall, outStorySignpost, outStoryBridgeBollard,
                outBasaltHexCluster, outQuartzCrystalCluster, outIceCliffWall, outIcicleCascade,
                outTiltedCommTower, outBrokenViaductSpan, outDesertMegapipeSpan, outDesertSiloBase,
                outShaleOutcrop, outSulfurVentCone,
                tmpTerrace, tmpSlab, tmpTwin, tmpPillar, tmpButtress,
                outCounts);
        }

        public static void RunTile(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            NativeArray<TerrainPropInstance> outOak,
            NativeArray<TerrainPropInstance> outBirch,
            NativeArray<TerrainPropInstance> outWillow,
            NativeArray<TerrainPropInstance> outPine,
            NativeArray<TerrainPropInstance> outDeadSnag,
            NativeArray<TerrainPropInstance> outNurseLog,
            NativeArray<TerrainPropInstance> outStump,
            NativeArray<TerrainPropInstance> outCutbankStraight,
            NativeArray<TerrainPropInstance> outCutbankCurveOut,
            NativeArray<TerrainPropInstance> outCutbankEnd,
            NativeArray<TerrainPropInstance> outCutbankSlumpFan,
            NativeArray<TerrainPropInstance> outScreeA,
            NativeArray<TerrainPropInstance> outScreeB,
            NativeArray<TerrainPropInstance> outCobbleCoarse,
            NativeArray<TerrainPropInstance> outCobbleFine,
            NativeArray<TerrainPropInstance> outTreeUmbrella,
            NativeArray<TerrainPropInstance> outTreeSlenderTall,
            NativeArray<TerrainPropInstance> outTreeBlossom,
            NativeArray<TerrainPropInstance> outTreeHalfDead,
            NativeArray<TerrainPropInstance> outShrubLush,
            NativeArray<TerrainPropInstance> outShrubDry,
            NativeArray<TerrainPropInstance> outVineHanging,
            NativeArray<TerrainPropInstance> outCragPeakA,
            NativeArray<TerrainPropInstance> outCragPeakB,
            NativeArray<TerrainPropInstance> outCragRidgeSpur,
            NativeArray<TerrainPropInstance> outStoryWoodFence,
            NativeArray<TerrainPropInstance> outStoryStoneWall,
            NativeArray<TerrainPropInstance> outStorySignpost,
            NativeArray<TerrainPropInstance> outStoryBridgeBollard,
            NativeArray<TerrainPropInstance> outBasaltHexCluster,
            NativeArray<TerrainPropInstance> outQuartzCrystalCluster,
            NativeArray<TerrainPropInstance> outIceCliffWall,
            NativeArray<TerrainPropInstance> outIcicleCascade,
            NativeArray<TerrainPropInstance> outTiltedCommTower,
            NativeArray<TerrainPropInstance> outBrokenViaductSpan,
            NativeArray<TerrainPropInstance> outDesertMegapipeSpan,
            NativeArray<TerrainPropInstance> outDesertSiloBase,
            NativeArray<TerrainPropInstance> outShaleOutcrop,
            NativeArray<TerrainPropInstance> outSulfurVentCone,
            NativeArray<TerrainPropInstance> outCragSteppedTerrace,
            NativeArray<TerrainPropInstance> outCragTiltedSlab,
            NativeArray<TerrainPropInstance> outCragTwinSpire,
            NativeArray<TerrainPropInstance> outCragErodedPillar,
            NativeArray<TerrainPropInstance> outCragFracturedButtress,
            NativeArray<int> outCounts)
        {
            if (plan == null || !plan.IsCreated)
            {
                for (int i = 0; i < outCounts.Length; i++) outCounts[i] = 0;
                return;
            }
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var job = new JobBuildEcoPropTileV6
            {
                Planet = plan.Planet,
                PlanetSeed = plan.PlanetSeed,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Eco = eco,
                OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                TileX = tileX,
                TileZ = tileZ,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                OutOak = outOak,
                OutBirch = outBirch,
                OutWillow = outWillow,
                OutPine = outPine,
                OutDeadSnag = outDeadSnag,
                OutNurseLog = outNurseLog,
                OutStump = outStump,
                OutCutbankStraight = outCutbankStraight,
                OutCutbankCurveOut = outCutbankCurveOut,
                OutCutbankEnd = outCutbankEnd,
                OutCutbankSlumpFan = outCutbankSlumpFan,
                OutScreeA = outScreeA,
                OutScreeB = outScreeB,
                OutCobbleCoarse = outCobbleCoarse,
                OutCobbleFine = outCobbleFine,
                OutTreeUmbrella = outTreeUmbrella,
                OutTreeSlenderTall = outTreeSlenderTall,
                OutTreeBlossom = outTreeBlossom,
                OutTreeHalfDead = outTreeHalfDead,
                OutShrubLush = outShrubLush,
                OutShrubDry = outShrubDry,
                OutVineHanging = outVineHanging,
                OutCragPeakA = outCragPeakA,
                OutCragPeakB = outCragPeakB,
                OutCragRidgeSpur = outCragRidgeSpur,
                OutStoryWoodFence = outStoryWoodFence,
                OutStoryStoneWall = outStoryStoneWall,
                OutStorySignpost = outStorySignpost,
                OutStoryBridgeBollard = outStoryBridgeBollard,
                OutBasaltHexCluster = outBasaltHexCluster,
                OutQuartzCrystalCluster = outQuartzCrystalCluster,
                OutIceCliffWall = outIceCliffWall,
                OutIcicleCascade = outIcicleCascade,
                OutTiltedCommTower = outTiltedCommTower,
                OutBrokenViaductSpan = outBrokenViaductSpan,
                OutDesertMegapipeSpan = outDesertMegapipeSpan,
                OutDesertSiloBase = outDesertSiloBase,
                OutShaleOutcrop = outShaleOutcrop,
                OutSulfurVentCone = outSulfurVentCone,
                OutCragSteppedTerrace = outCragSteppedTerrace,
                OutCragTiltedSlab = outCragTiltedSlab,
                OutCragTwinSpire = outCragTwinSpire,
                OutCragErodedPillar = outCragErodedPillar,
                OutCragFracturedButtress = outCragFracturedButtress,
                OutCounts = outCounts,
            };
            job.Run();
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildEcoPropTileV6 : IJob
    {
        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;
        public TerrainEcologyParamsBlittable Eco;
        public float3 OriginOffset;

        public int TileX;
        public int TileZ;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        // 4 树种 + 枯木/倒木（Streamer 按距相机距离自动拆分 LOD0/1/2 + ShadowProxy）
        public NativeArray<TerrainPropInstance> OutOak;
        public NativeArray<TerrainPropInstance> OutBirch;
        public NativeArray<TerrainPropInstance> OutWillow;
        public NativeArray<TerrainPropInstance> OutPine;
        public NativeArray<TerrainPropInstance> OutDeadSnag;
        public NativeArray<TerrainPropInstance> OutNurseLog;
        public NativeArray<TerrainPropInstance> OutStump;

        // 4 件内凹悬挑裸根断层模块
        public NativeArray<TerrainPropInstance> OutCutbankStraight;
        public NativeArray<TerrainPropInstance> OutCutbankCurveOut;
        public NativeArray<TerrainPropInstance> OutCutbankEnd;
        public NativeArray<TerrainPropInstance> OutCutbankSlumpFan;

        // 4 件重力碎石与河床分级鹅卵石簇
        public NativeArray<TerrainPropInstance> OutScreeA;
        public NativeArray<TerrainPropInstance> OutScreeB;
        public NativeArray<TerrainPropInstance> OutCobbleCoarse;
        public NativeArray<TerrainPropInstance> OutCobbleFine;

        // 4 种多样树形（宽冠伞树 / 高挑细干疏枝 / 花树 / 半枯枝老树）+ 2 态灌木 + 悬垂藤蔓
        public NativeArray<TerrainPropInstance> OutTreeUmbrella;
        public NativeArray<TerrainPropInstance> OutTreeSlenderTall;
        public NativeArray<TerrainPropInstance> OutTreeBlossom;
        public NativeArray<TerrainPropInstance> OutTreeHalfDead;
        public NativeArray<TerrainPropInstance> OutShrubLush;
        public NativeArray<TerrainPropInstance> OutShrubDry;
        public NativeArray<TerrainPropInstance> OutVineHanging;
        public NativeArray<TerrainPropInstance> OutCragPeakA;
        public NativeArray<TerrainPropInstance> OutCragPeakB;
        public NativeArray<TerrainPropInstance> OutCragRidgeSpur;
        public NativeArray<TerrainPropInstance> OutStoryWoodFence;
        public NativeArray<TerrainPropInstance> OutStoryStoneWall;
        public NativeArray<TerrainPropInstance> OutStorySignpost;
        public NativeArray<TerrainPropInstance> OutStoryBridgeBollard;
        public NativeArray<TerrainPropInstance> OutBasaltHexCluster;
        public NativeArray<TerrainPropInstance> OutQuartzCrystalCluster;
        public NativeArray<TerrainPropInstance> OutIceCliffWall;
        public NativeArray<TerrainPropInstance> OutIcicleCascade;
        public NativeArray<TerrainPropInstance> OutTiltedCommTower;
        public NativeArray<TerrainPropInstance> OutBrokenViaductSpan;
        public NativeArray<TerrainPropInstance> OutDesertMegapipeSpan;
        public NativeArray<TerrainPropInstance> OutDesertSiloBase;
        public NativeArray<TerrainPropInstance> OutShaleOutcrop;
        public NativeArray<TerrainPropInstance> OutSulfurVentCone;
        public NativeArray<TerrainPropInstance> OutCragSteppedTerrace;
        public NativeArray<TerrainPropInstance> OutCragTiltedSlab;
        public NativeArray<TerrainPropInstance> OutCragTwinSpire;
        public NativeArray<TerrainPropInstance> OutCragErodedPillar;
        public NativeArray<TerrainPropInstance> OutCragFracturedButtress;
        public NativeArray<int> OutCounts; // 0..28 原有, 29..38 生态结构套件, 39..43 多态复合山体岩块套件

        public void Execute()
        {
            for (int i = 0; i < OutCounts.Length; i++) OutCounts[i] = 0;
            int cOak = 0, cBirch = 0, cWillow = 0, cPine = 0;
            int cSnag = 0, cLog = 0, cStump = 0;
            int cCbStraight = 0, cCbCurve = 0, cCbEnd = 0, cCbFan = 0;
            int cScreeA = 0, cScreeB = 0, cCobCoarse = 0, cCobFine = 0;
            int cUmbrella = 0, cSlender = 0, cBlossom = 0, cHalfDead = 0;
            int cShrubLush = 0, cShrubDry = 0, cVine = 0;
            int cCragA = 0, cCragB = 0, cCragSpur = 0;
            int cCragTerrace = 0, cCragSlab = 0, cCragTwin = 0, cCragPillar = 0, cCragButtress = 0;
            int cStoryFence = 0, cStoryWall = 0, cStorySign = 0, cStoryBollard = 0;

            const float TileSize = TerrainV6EcoPropConst.TileSizeM;
            float minWx = TileX * TileSize;
            float minWz = TileZ * TileSize;
            float maxWx = minWx + TileSize;
            float maxWz = minWz + TileSize;
            int iSeed = unchecked((int)PlanetSeed);
            float2 windDir = Eco.GetPrevailingWindDir();

            // ── 1. 4 树种生态核化团块 + 河岸垂柳 + 老林 5%~10% 倒木/枯立木 ──
            var trees = new NativeList<EcoTreeInstance>(32, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides, in Eco,
                minWx, minWz, maxWx, maxWz, 0.0f, ref trees);

            var localZones = new NativeList<int>(24, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in Zones, in BucketRanges, in BucketZoneIndices,
                (int)math.floor(minWx - 6f), (int)math.floor(minWz - 6f),
                (int)math.ceil(maxWx + 6f), (int)math.ceil(maxWz + 6f),
                ref localZones);
            NativeArray<int> sortedArr = localZones.AsArray();

            for (int i = 0; i < trees.Length; i++)
            {
                EcoTreeInstance t = trees[i];
                if (t.PosXZ.x < minWx || t.PosXZ.x >= maxWx || t.PosXZ.y < minWz || t.PosXZ.y >= maxWz) continue;
                // 严防树木落在高海拔岩雪山体主峰/岩棱内部出现悬空穿冠
                if (t.GroundY >= 12.2f) continue;

                // 顺盛行风施加迎风旗形微偏倾（4°~8.5°）
                quaternion qYaw = quaternion.RotateY(math.radians(t.YawDeg));
                quaternion qRot = qYaw;
                if (t.DeadwoodKind == (byte)EcoDeadwoodKind.Alive && t.FlagTiltDeg > 0.2f)
                {
                    float3 tiltAxis = math.normalizesafe(new float3(-windDir.y, 0f, windDir.x), new float3(0f, 0f, 1f));
                    qRot = math.mul(quaternion.AxisAngle(tiltAxis, math.radians(t.FlagTiltDeg)), qYaw);
                }

                // 多样树形分流（严格沿用 #18/#24 变体契约：0=Oak/伞树, 1=Birch/高挑细干, 2=Willow, 3=Pine, 4=Deadwood, 5=Blossom, 9=HalfDead）
                uint divHash = FastNoiseLite.HashUint(unchecked((uint)t.WearSeed), (uint)(i * 31 + TileX * 13), (uint)(TileZ * 17 + 7), PlanetSeed ^ 0x44495654u);
                float divRoll = (divHash & 0x3FFu) * (1.0f / 1023.0f);
                byte wearDiverse = (byte)((divHash >> 10) & 0xFFu); // 均匀 [0..255] 驱动 Shader 换色翻倍
                int treeRoute = 0; // 0=Oak,1=Birch,2=Willow,3=Pine,4=Umbrella,5=SlenderTall,6=Blossom,7=HalfDead
                byte variant;
                if (t.DeadwoodKind != (byte)EcoDeadwoodKind.Alive)
                {
                    variant = 4;
                }
                else
                {
                    switch ((EcoTreeSpecies)t.SpeciesId)
                    {
                        case EcoTreeSpecies.SilverBirch:
                            if (divRoll < 0.38f) { treeRoute = 5; variant = 1; }
                            else if (divRoll < 0.50f) { treeRoute = 6; variant = 5; }
                            else { treeRoute = 1; variant = 1; }
                            break;
                        case EcoTreeSpecies.RiparianWillow:
                            treeRoute = 2; variant = 2;
                            break;
                        case EcoTreeSpecies.UplandPine:
                            if (divRoll < 0.11f && t.AgeCohort >= 1) { treeRoute = 7; variant = 9; }
                            else { treeRoute = 3; variant = 3; }
                            break;
                        default:
                            if (divRoll < (t.AgeCohort == 0 ? 0.38f : 0.22f)) { treeRoute = 4; variant = 0; }
                            else if (divRoll < (t.AgeCohort == 0 ? 0.50f : 0.35f) && t.GroundY > TerrainV6Const.DefaultWaterLevelY + 1.85f) { treeRoute = 6; variant = 5; }
                            else if (divRoll < (t.AgeCohort == 0 ? 0.59f : 0.44f)) { treeRoute = 7; variant = 9; }
                            else { treeRoute = 0; variant = 0; }
                            break;
                    }
                }

                // 根颈下埋 0.14m 防斜坡露根
                float buryY = t.DeadwoodKind == (byte)EcoDeadwoodKind.FallenNurseLog ? -0.06f : -0.14f;
                var inst = new TerrainPropInstance
                {
                    PositionWS = new float3(OriginOffset.x + t.PosXZ.x, OriginOffset.y + t.GroundY + buryY, OriginOffset.z + t.PosXZ.y),
                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qRot),
                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(t.ScaleXZ, t.ScaleY),
                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(t.ScaleXZ, 0, TerrainPropPackV6.KindFlagScatter),
                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.TemperateValley, variant, wearDiverse, 255),
                    AuxMeta = TerrainPropPackV6.PackAux(t.SpeciesId, t.AgeCohort, TerrainPropPackV6.KindFlagScatter),
                };

                if (t.DeadwoodKind == (byte)EcoDeadwoodKind.StandingSnag) { if (cSnag < OutDeadSnag.Length) OutDeadSnag[cSnag++] = inst; }
                else if (t.DeadwoodKind == (byte)EcoDeadwoodKind.FallenNurseLog) { if (cLog < OutNurseLog.Length) OutNurseLog[cLog++] = inst; }
                else if (t.DeadwoodKind == (byte)EcoDeadwoodKind.WeatheredStump) { if (cStump < OutStump.Length) OutStump[cStump++] = inst; }
                else
                {
                    switch (treeRoute)
                    {
                        case 1: if (cBirch < OutBirch.Length) OutBirch[cBirch++] = inst; break;
                        case 2: if (cWillow < OutWillow.Length) OutWillow[cWillow++] = inst; break;
                        case 3: if (cPine < OutPine.Length) OutPine[cPine++] = inst; break;
                        case 4: if (cUmbrella < OutTreeUmbrella.Length) OutTreeUmbrella[cUmbrella++] = inst; break;
                        case 5: if (cSlender < OutTreeSlenderTall.Length) OutTreeSlenderTall[cSlender++] = inst; break;
                        case 6: if (cBlossom < OutTreeBlossom.Length) OutTreeBlossom[cBlossom++] = inst; break;
                        case 7: if (cHalfDead < OutTreeHalfDead.Length) OutTreeHalfDead[cHalfDead++] = inst; break;
                        default: if (cOak < OutOak.Length) OutOak[cOak++] = inst; break;
                    }

                    // ECO-R14 林缘灌木裙（面向开阔草坡的 2.5~6.5m 外缘弧段，受 ForestEdgeShrubSkirtRatio 驱动，严守雪线/道路/核心区净空）
                    float skirtRatio = math.clamp(Eco.ForestEdgeShrubSkirtRatio > 0.01f ? Eco.ForestEdgeShrubSkirtRatio : 0.58f, 0.20f, 0.85f);
                    int shrubTries = (t.AgeCohort == 0) ? 2 : 3;
                    for (int si = 0; si < shrubTries && cShrubLush < OutShrubLush.Length; si++)
                    {
                        uint sh = FastNoiseLite.HashUint(divHash, (uint)(si * 23 + 3), 0x53485242u, PlanetSeed);
                        if (((sh & 0xFFu) * (1.0f / 255.0f)) > skirtRatio) continue;
                        float ang = ((sh >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                        float dist = math.lerp(2.5f, 6.4f, ((sh >> 16) & 0xFFu) * (1.0f / 255.0f));
                        math.sincos(ang, out float sa, out float ca);
                        float sx = t.PosXZ.x + ca * dist;
                        float sz = t.PosXZ.y + sa * dist;
                        if (sx < minWx || sx >= maxWx || sz < minWz || sz >= maxWz) continue;
                        float sdxC = sx - Planet.CoreX;
                        float sdzC = sz - Planet.CoreY;
                        if (Planet.StartGuaranteeEnabled != 0 && (sdxC * sdxC + sdzC * sdzC) < 25.0f * 25.0f) continue;

                        float sH = TerrainV6EcologySampler.EvaluateWithNormalAndCurv(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            sx, sz, 0.9f, out float3 sNrm, out _, out _, out float sRoad, out float sPad, out byte sBiome, out byte sOc, out _, out _);
                        if (sOc != 0 || sRoad > 0.08f || sPad > 0.12f || sH < TerrainV6Const.DefaultWaterLevelY + 0.45f) continue;
                        if (sBiome != BiomeIdV6.ReturnValley && sBiome != BiomeIdV6.TemperateValley && sBiome != BiomeIdV6.OvergrownJungle) continue;
                        TerrainEcologyField.ComputeSlopeAndAspect(sNrm, out float sSlopeDeg, out _, out _);
                        float sSnow = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(sx, sz), sH, sNrm.y, in Eco);
                        if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(sH, sSlopeDeg, sSnow, in Eco)) continue;

                        TerrainV6EcologySampler.EvaluateRoadRiverContext(PlanetSeed, in Zones, in sortedArr, sx, sz, sH - TerrainV6Const.DefaultWaterLevelY,
                            out float sRoadDist, out float sRoadHW, out _, out _, out _, out _, out _);
                        if (sRoadDist < sRoadHW + 1.35f) continue;

                        float sc = math.lerp(0.62f, 1.28f, ((sh >> 20) & 0x0Fu) * (1.0f / 15.0f));
                        OutShrubLush[cShrubLush++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + sx, OriginOffset.y + sH - 0.06f, OriginOffset.z + sz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(ang)),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, sc * math.lerp(0.78f, 1.12f, ((sh >> 24) & 0x0Fu) * (1.0f / 15.0f))),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(sBiome, 6, (byte)((sh >> 24) & 0xFFu), 255),
                            AuxMeta = TerrainPropPackV6.PackAux(6, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }

                    // 攀爬/悬垂藤蔓（挂老橡/伞树/垂柳树干侧，variant=8）
                    bool vineHost = (treeRoute == 0 || treeRoute == 2 || treeRoute == 4 || treeRoute == 7);
                    float vineProb = (treeRoute == 2) ? 0.45f : ((treeRoute == 4 || treeRoute == 7) ? 0.34f : 0.22f);
                    if (vineHost && cVine < OutVineHanging.Length && (((divHash >> 20) & 0xFFu) * (1.0f / 255.0f)) < vineProb)
                    {
                        float vAng = ((divHash >> 12) & 0xFFu) * (6.2831853f / 256.0f);
                        math.sincos(vAng, out float vsa, out float vca);
                        float trunkOff = 0.34f * t.ScaleXZ;
                        float vSc = math.lerp(0.75f, 1.25f, ((divHash >> 24) & 0xFFu) * (1.0f / 255.0f));
                        float vY = t.GroundY + math.lerp(0.15f, 0.95f, ((divHash >> 16) & 0x0Fu) * (1.0f / 15.0f));
                        OutVineHanging[cVine++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + t.PosXZ.x + vca * trunkOff, OriginOffset.y + vY, OriginOffset.z + t.PosXZ.y + vsa * trunkOff),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(vAng + math.PI * 0.5f)),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(vSc * 0.72f, vSc),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(vSc * 0.72f, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.TemperateValley, 8, (byte)((divHash >> 18) & 0xFFu), 255),
                            AuxMeta = TerrainPropPackV6.PackAux(8, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }
                }
            }
            trees.Dispose();

            // ── 2. 外弯凹岸 4 件内凹悬挑裸根断层 3D 模块（彻底取代旧绿海绵）+ 悬垂藤蔓挂崖唇 ──
            var cutbanks = new NativeList<EcoCutbankPlacement>(24, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicCutbanksForRegion(
                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides, in Eco,
                minWx, minWz, maxWx, maxWz, ref cutbanks);

            for (int i = 0; i < cutbanks.Length; i++)
            {
                EcoCutbankPlacement cb = cutbanks[i];
                if (cb.PositionWS.x < minWx || cb.PositionWS.x >= maxWx || cb.PositionWS.z < minWz || cb.PositionWS.z >= maxWz) continue;

                // 本地 -Z 朝向河水（OutwardToRiverXZ），+Z 朝向陆地背岸（匹配 M_B2FBX 约定）
                float3 intoLand = math.normalizesafe(new float3(-cb.OutwardToRiverXZ.x, 0f, -cb.OutwardToRiverXZ.y), new float3(0f, 0f, 1f));
                quaternion q = quaternion.LookRotationSafe(intoLand, new float3(0f, 1f, 0f));

                var inst = new TerrainPropInstance
                {
                    PositionWS = new float3(OriginOffset.x + cb.PositionWS.x, OriginOffset.y + cb.PositionWS.y, OriginOffset.z + cb.PositionWS.z),
                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(q),
                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(cb.ScaleXZ, cb.ScaleY),
                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(cb.ScaleXZ, 0, TerrainPropPackV6.KindFlagHero),
                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.TemperateValley, cb.ModuleKind, cb.WearSeed, 255),
                    AuxMeta = TerrainPropPackV6.PackAux(cb.ModuleKind, 0, TerrainPropPackV6.KindFlagHero),
                };

                switch ((EcoCutbankModuleKind)cb.ModuleKind)
                {
                    case EcoCutbankModuleKind.CurveOut6m: if (cCbCurve < OutCutbankCurveOut.Length) OutCutbankCurveOut[cCbCurve++] = inst; break;
                    case EcoCutbankModuleKind.End3m: if (cCbEnd < OutCutbankEnd.Length) OutCutbankEnd[cCbEnd++] = inst; break;
                    case EcoCutbankModuleKind.SlumpFan: if (cCbFan < OutCutbankSlumpFan.Length) OutCutbankSlumpFan[cCbFan++] = inst; break;
                    default: if (cCbStraight < OutCutbankStraight.Length) OutCutbankStraight[cCbStraight++] = inst; break;
                }

                // ECO-R15 陡坎三层“包边藏缝”：顶层（坎顶 0~1.2m 低灌木 + 垂挂藤蔓遮盖 45%~65% 上沿硬线）+ 底层（坎脚 0~2m 半埋滚石与碎石裙）
                if (cb.ModuleKind != (byte)EcoCutbankModuleKind.SlumpFan)
                {
                    float topHideRatio = math.clamp(Eco.CutbankTopHideRatio > 0.01f ? Eco.CutbankTopHideRatio : 0.55f, 0.20f, 0.80f);
                    float baseRubbleDens = math.clamp(Eco.CutbankBaseRubbleDensity > 0.01f ? Eco.CutbankBaseRubbleDensity : 1.10f, 0.30f, 1.80f);
                    float2 cbAlong = new float2(-cb.OutwardToRiverXZ.y, cb.OutwardToRiverXZ.x);

                    // 顶层：垂挂藤蔓帘 + 贴边低灌木
                    uint topH = FastNoiseLite.HashUint(cb.WearSeed, (uint)(i * 19 + 7), 0x43425450u, PlanetSeed);
                    if (cVine < OutVineHanging.Length && ((topH & 0xFFu) * (1.0f / 255.0f)) < topHideRatio)
                    {
                        float vSc = math.lerp(0.62f, 0.92f, (cb.WearSeed * (1.0f / 255.0f)));
                        float dropH = math.clamp(cb.ScaleY * 1.45f, 1.3f, 2.5f);
                        float vY = cb.PositionWS.y - dropH;
                        if (vY < Eco.SnowlineNoFloraY)
                        {
                            OutVineHanging[cVine++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(
                                    OriginOffset.x + cb.PositionWS.x + cb.OutwardToRiverXZ.x * 0.24f,
                                    OriginOffset.y + vY,
                                    OriginOffset.z + cb.PositionWS.z + cb.OutwardToRiverXZ.y * 0.24f),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(q),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(vSc, vSc * 0.88f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(vSc, 0, TerrainPropPackV6.KindFlagScatter),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.TemperateValley, 8, cb.WearSeed, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(8, 0, TerrainPropPackV6.KindFlagScatter),
                            };
                        }
                    }

                    int topShrubTries = 2;
                    for (int ts = 0; ts < topShrubTries && cShrubLush < OutShrubLush.Length; ts++)
                    {
                        uint sh = FastNoiseLite.HashUint(topH, (uint)(ts * 17 + 1), 0x43425348u, PlanetSeed);
                        if (((sh & 0xFFu) * (1.0f / 255.0f)) > topHideRatio) continue;
                        float alongOff = ((((sh >> 8) & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * 4.4f;
                        float landOff = math.lerp(0.28f, 1.15f, ((sh >> 16) & 0xFFu) * (1.0f / 255.0f));
                        float tx = cb.PositionWS.x - cb.OutwardToRiverXZ.x * landOff + cbAlong.x * alongOff;
                        float tz = cb.PositionWS.z - cb.OutwardToRiverXZ.y * landOff + cbAlong.y * alongOff;
                        if (tx < minWx || tx >= maxWx || tz < minWz || tz >= maxWz) continue;
                        float tH = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            tx, tz, out _, out float tRoad, out _, out _, out byte tBio, out _, out byte tOc, out _, out _, out _);
                        if (tOc != 0 || tRoad > 0.08f || tH >= Eco.SnowlineNoFloraY) continue;
                        if (tBio != BiomeIdV6.ReturnValley && tBio != BiomeIdV6.TemperateValley && tBio != BiomeIdV6.OvergrownJungle) continue;
                        float sSc = math.lerp(0.65f, 1.05f, ((sh >> 20) & 0x0Fu) * (1.0f / 15.0f));
                        OutShrubLush[cShrubLush++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + tx, OriginOffset.y + tH - 0.14f, OriginOffset.z + tz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(((sh >> 12) & 0xFFu) * (6.2831853f / 256.0f))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sSc * 1.15f, sSc * 0.72f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sSc * 1.15f, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(tBio, 6, (byte)((sh >> 24) & 0xFFu), 255),
                            AuxMeta = TerrainPropPackV6.PackAux(6, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }

                    // 底层：坎脚 0.45~1.95m 半埋 30%~45% 咬合滚石与碎石裙收口
                    int rubbleCount = math.clamp((int)math.round(1.8f * baseRubbleDens), 1, 4);
                    for (int rb = 0; rb < rubbleCount; rb++)
                    {
                        uint rh = FastNoiseLite.HashUint(topH, (uint)(rb * 29 + 5), 0x43425242u, PlanetSeed);
                        float alongOff = ((((rh >> 8) & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * 4.8f;
                        float rivOff = math.lerp(0.65f, 1.95f, ((rh >> 16) & 0xFFu) * (1.0f / 255.0f));
                        float rx = cb.PositionWS.x + cb.OutwardToRiverXZ.x * rivOff + cbAlong.x * alongOff;
                        float rz = cb.PositionWS.z + cb.OutwardToRiverXZ.y * rivOff + cbAlong.y * alongOff;
                        if (rx < minWx || rx >= maxWx || rz < minWz || rz >= maxWz) continue;
                        float rH = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            rx, rz, out _, out float rRoad, out _, out _, out byte rBio, out _, out byte rOc, out _, out _, out _);
                        if (rOc != 0 || rRoad > 0.10f || rH < TerrainV6Const.DefaultWaterLevelY - 0.08f) continue;
                        float rSc = math.lerp(0.78f, 1.42f, ((rh >> 20) & 0x0Fu) * (1.0f / 15.0f));
                        var rInst = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + rx, OriginOffset.y + rH - 0.12f * rSc, OriginOffset.z + rz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(((rh >> 12) & 0xFFu) * (6.2831853f / 256.0f))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(rSc, rSc * 0.86f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(rSc, 0, TerrainPropPackV6.KindFlagHero),
                            VisualPack = TerrainPropPackV6.PackVisual(rBio, (byte)(rb & 1), (byte)((rh >> 24) & 0xFFu), 255),
                            AuxMeta = TerrainPropPackV6.PackAux((ushort)(rb & 1), 0, TerrainPropPackV6.KindFlagHero),
                        };
                        if ((rb & 1) == 0) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                        else { if (cCobCoarse < OutCobbleCoarse.Length) OutCobbleCoarse[cCobCoarse++] = rInst; }
                    }
                }
            }
            cutbanks.Dispose();

            // ── 3. 草原无草裸斑重力碎石簇 + 裸露河床水力分级立体鹅卵石簇（4m 确定性格网，无阴影零重负） ──

            // 3a. 25m 母岩下坡扇尾重力碎石（反粒序：距母岩越远坡脚碎石越大）
            if (Eco.ScreeClusterDensity > 0.01f)
            {
                var rocks = new NativeList<EcoAnchorRock>(10, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicMotherRocksForRegion(
                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides,
                    minWx, minWz, maxWx, maxWz, 5.0f, ref rocks);

                for (int ri = 0; ri < rocks.Length; ri++)
                {
                    EcoAnchorRock rock = rocks[ri];
                    int screeFanCount = math.clamp((int)math.round(2.5f * Eco.ScreeClusterDensity), 1, 6);
                    float downYaw = math.atan2(rock.DownslopeDir.y, rock.DownslopeDir.x);

                    for (int si = 0; si < screeFanCount; si++)
                    {
                        uint sh = FastNoiseLite.HashUint(rock.WearSeed, (uint)(ri * 17 + si), 0x53435245u, PlanetSeed);
                        float uDist = ((sh & 0xFFu) * (1.0f / 255.0f));
                        float uAng = ((((sh >> 8) & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * 1.46f; // ±42° 下坡扇区
                        float dist = math.lerp(rock.RadiusM + 0.45f, rock.RadiusM + 2.85f, uDist);
                        math.sincos(downYaw + uAng, out float sa, out float ca);
                        float sx = rock.PosXZ.x + ca * dist;
                        float sz = rock.PosXZ.y + sa * dist;
                        if (sx < minWx || sx >= maxWx || sz < minWz || sz >= maxWz) continue;

                        float sH = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            sx, sz, out _, out float sRoad, out _, out float sPad, out byte sBiome, out _, out byte sOc, out _, out _, out _);
                        if (sOc != 0 || sRoad > 0.10f || sPad > 0.15f || sH < TerrainV6Const.DefaultWaterLevelY + 0.10f) continue;

                        // 反粒序重力分选：越靠近扇尾坡脚 uDist -> 1 块径越大！
                        float talusSc = TerrainEcologyField.EvaluateGravityTalusScale(uDist, 0.72f, 1.38f);
                        float yaw = ((sh >> 16) & 0xFFu) * (360.0f / 256.0f);
                        var inst = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + sx, OriginOffset.y + sH - 0.04f, OriginOffset.z + sz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yaw))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(talusSc, talusSc * 0.90f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(talusSc, 0, TerrainPropPackV6.KindFlagHero),
                            VisualPack = TerrainPropPackV6.PackVisual(sBiome, (byte)(si & 1), (byte)((sh >> 24) & 0xFFu), 255),
                            AuxMeta = TerrainPropPackV6.PackAux((ushort)(si & 1), 0, TerrainPropPackV6.KindFlagHero),
                        };
                        if ((si & 1) == 0) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = inst; }
                        else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = inst; }
                    }

                    // ECO-R17 母岩背阴/下风侧护卫低灌木（雪线以下 + 避开道路净距）
                    if (cShrubLush < OutShrubLush.Length && rock.GroundY < Eco.SnowlineNoFloraY - 0.5f)
                    {
                        uint gsh = FastNoiseLite.HashUint(rock.WearSeed, (uint)(ri * 31 + 11), 0x4E555253u, PlanetSeed);
                        if (((gsh & 0xFFu) * (1.0f / 255.0f)) < 0.72f)
                        {
                            float2 shelterDir = math.normalizesafe(windDir + new float2(0f, 1.0f), new float2(0f, 1.0f));
                            float sYaw = math.atan2(shelterDir.y, shelterDir.x) + ((((gsh >> 8) & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * 1.1f;
                            math.sincos(sYaw, out float ssa, out float sca);
                            float gDist = rock.RadiusM + math.lerp(0.50f, 1.20f, ((gsh >> 16) & 0xFFu) * (1.0f / 255.0f));
                            float gx = rock.PosXZ.x + sca * gDist;
                            float gz = rock.PosXZ.y + ssa * gDist;
                            if (gx >= minWx && gx < maxWx && gz >= minWz && gz < maxWz)
                            {
                                float gH = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                    gx, gz, out _, out float gRoad, out _, out float gPad, out byte gBio, out _, out byte gOc, out _, out _, out _);
                                if (gOc == 0 && gRoad < 0.08f && gPad < 0.14f && gH >= TerrainV6Const.DefaultWaterLevelY + 0.45f && gH < Eco.SnowlineNoFloraY &&
                                    (gBio == BiomeIdV6.ReturnValley || gBio == BiomeIdV6.TemperateValley || gBio == BiomeIdV6.OvergrownJungle))
                                {
                                    float gSc = math.lerp(0.58f, 0.92f, ((gsh >> 20) & 0x0Fu) * (1.0f / 15.0f));
                                    OutShrubLush[cShrubLush++] = new TerrainPropInstance
                                    {
                                        PositionWS = new float3(OriginOffset.x + gx, OriginOffset.y + gH - 0.06f, OriginOffset.z + gz),
                                        RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(sYaw)),
                                        ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(gSc, gSc * 0.88f),
                                        ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(gSc, 0, TerrainPropPackV6.KindFlagScatter),
                                        VisualPack = TerrainPropPackV6.PackVisual(gBio, 6, (byte)((gsh >> 24) & 0xFFu), 255),
                                        AuxMeta = TerrainPropPackV6.PackAux(6, 0, TerrainPropPackV6.KindFlagScatter),
                                    };
                                }
                            }
                        }
                    }
                }
                rocks.Dispose();
            }

            // 3b. 4m 稀疏扫描：裸斑风化碎石簇 + 辫状河床分级立体鹅卵石簇（粗卵石迎水尖头覆瓦叠置，细卵石浅滩尾缘）
            const float WaterY = TerrainV6Const.DefaultWaterLevelY;
            const int StepM = 4;
            int cells = (int)(TileSize / StepM);
            for (int cz = 0; cz < cells; cz++)
            {
                for (int cx = 0; cx < cells; cx++)
                {
                    int gx = TileX * cells + cx;
                    int gz = TileZ * cells + cz;
                    uint h = FastNoiseLite.HashUint(unchecked((uint)gx), unchecked((uint)gz), 0x434F4242u, PlanetSeed);

                    float wx = minWx + (cx + 0.18f + ((h & 0xFFu) * (0.64f / 255.0f))) * StepM;
                    float wz = minWz + (cz + 0.18f + (((h >> 8) & 0xFFu) * (0.64f / 255.0f))) * StepM;

                    float dxCore = wx - Planet.CoreX;
                    float dzCore = wz - Planet.CoreY;
                    if (Planet.StartGuaranteeEnabled != 0 && (dxCore * dxCore + dzCore * dzCore) < 15.0f * 15.0f) continue;

                    float hC = TerrainV6EcologySampler.EvaluateWithNormalAndCurv(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                        wx, wz, 1.0f,
                        out float3 nrm, out float planCurv, out float profCurv,
                        out float roadMask, out float padMask, out byte biome, out byte isOc, out _, out float meadowW);

                    if (isOc != 0 || roadMask > 0.14f || padMask > 0.16f) continue;
                    if (biome != BiomeIdV6.TemperateValley && biome != BiomeIdV6.ReturnValley && meadowW < 0.25f) continue;

                    float handM = hC - WaterY;
                    TerrainEcologyField.ComputeSlopeAndAspect(nrm, out float slopeDeg, out float slopeGrade, out _);
                    TerrainV6EcologySampler.EvaluateRoadRiverContext(
                        PlanetSeed, in Zones, in sortedArr, wx, wz, handM,
                        out _, out _, out _, out float2 flowDir, out float riverProx01, out float riverDryCore01, out float paleo01);

                    // (i) 裸露河床分级立体鹅卵石簇（HAND ∈ [-0.14m .. +0.36m] 且在河道冲积带内）
                    if (riverProx01 > 0.22f && handM >= -0.14f && handM <= 0.36f && slopeDeg < 22.0f)
                    {
                        TerrainEcologyField.EvaluateBraidedBarAndSorting(
                            iSeed, new float2(wx, wz), flowDir, riverDryCore01, handM, in Eco,
                            out _, out float coarseW, out float fineW, out _, out _);

                        float roll = ((h >> 16) & 0xFFu) * (1.0f / 255.0f);
                        bool emitCoarse = coarseW > 0.30f && roll < (0.48f + coarseW * 0.36f);
                        bool emitFine = !emitCoarse && fineW > 0.22f && roll < (0.45f + fineW * 0.36f);

                        if (emitCoarse || emitFine)
                        {
                            // 粗卵石顺水流方向排列并微逆流倾角 12° 覆瓦叠置（Imbrication）
                            float flowYaw = math.atan2(flowDir.x, flowDir.y) + ((((h >> 24) & 0x0Fu) / 15f) - 0.5f) * 0.45f;
                            quaternion qFlow = quaternion.RotateY(flowYaw);
                            if (emitCoarse)
                            {
                                qFlow = math.mul(qFlow, quaternion.RotateX(math.radians(-12.0f)));
                            }
                            float sc = math.lerp(0.80f, 1.32f, ((h >> 20) & 0x0Fu) * (1.0f / 15.0f));
                            var inst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.03f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(qFlow),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, sc * 0.85f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(biome, (byte)(emitCoarse ? 2 : 3), (byte)((h >> 24) & 0xFFu), 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(emitCoarse ? 2 : 3), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if (emitCoarse) { if (cCobCoarse < OutCobbleCoarse.Length) OutCobbleCoarse[cCobCoarse++] = inst; }
                            else { if (cCobFine < OutCobbleFine.Length) OutCobbleFine[cCobFine++] = inst; }
                        }
                        continue;
                    }

                    // (ii) 草原无草裸斑区（浅土/陡肩/凸曲率）散布扁平微棱角风化碎石簇
                    if (Eco.ScreeClusterDensity > 0.01f && handM > 0.40f && slopeDeg > 14.0f && slopeDeg < 44.0f)
                    {
                        float macroMoist = FastNoiseLite.Fbm01(iSeed ^ 0x4D4F4943, wx, wz, 0.0085f, 2);
                        float twi01 = TerrainEcologyField.EvaluateTwi01(handM, slopeGrade, planCurv, paleo01, macroMoist);
                        float soilDepthM = TerrainEcologyField.EvaluateSoilDepthM(slopeGrade, profCurv, twi01, in Eco);
                        float2 downDir = math.normalizesafe(new float2(nrm.x, nrm.z), windDir);
                        float bareMask = TerrainEcologyField.EvaluateBarePatchMask(
                            iSeed, new float2(wx, wz), downDir, soilDepthM, slopeDeg, profCurv, 0.35f, in Eco, out _);

                        float prob = math.saturate(bareMask * 0.55f * Eco.ScreeClusterDensity);
                        float roll = ((h >> 16) & 0xFFu) * (1.0f / 255.0f);
                        if (bareMask > 0.36f && roll < prob)
                        {
                            // 反粒序：较低坡脚（slopeDeg 趋缓或较低 HAND）粒径略大
                            float downProgress = math.saturate(1.0f - (slopeDeg - 14.0f) / 30.0f);
                            float sc = TerrainEcologyField.EvaluateGravityTalusScale(downProgress, 0.68f, 1.30f);
                            float yaw = ((h >> 20) & 0xFFu) * (360.0f / 256.0f);
                            var inst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.04f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yaw))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, sc * 0.88f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(biome, (byte)(h & 1u), (byte)((h >> 24) & 0xFFu), 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = inst; }
                            else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = inst; }
                        }

                        // ECO-R15 沿未覆盖 3D Cutbank 的河岸陡土坎上下缘自动补边藏缝（顶沿低灌木遮折线 + 坡脚半埋碎石裙收口）
                        float cbTopRatio = math.clamp(Eco.CutbankTopHideRatio > 0.01f ? Eco.CutbankTopHideRatio : 0.55f, 0.20f, 0.80f);
                        float cbRubbleDens = math.clamp(Eco.CutbankBaseRubbleDensity > 0.01f ? Eco.CutbankBaseRubbleDensity : 1.10f, 0.30f, 1.80f);
                        float snowHere = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(wx, wz), hC, nrm.y, in Eco);
                        if (riverProx01 > 0.22f && handM >= 0.70f && handM <= 5.2f && slopeDeg >= 21.0f && slopeDeg <= 46.0f &&
                            snowHere <= 0.25f && hC < Eco.SnowlineNoFloraY)
                        {
                            float2 upDir = math.normalizesafe(new float2(-nrm.x, -nrm.z), new float2(1f, 0f));
                            // 上坡顶沿低灌木遮住刀切边
                            if (cShrubLush < OutShrubLush.Length && (((h >> 14) & 0xFFu) * (1.0f / 255.0f)) < cbTopRatio * 0.62f)
                            {
                                float tx = wx + upDir.x * 1.45f;
                                float tz = wz + upDir.y * 1.45f;
                                if (tx >= minWx && tx < maxWx && tz >= minWz && tz < maxWz)
                                {
                                    float tH = TerrainV6ContinuousField.EvaluatePointCore(
                                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                        tx, tz, out _, out float tRoad, out _, out _, out byte tBio, out _, out byte tOc, out _, out _, out _);
                                    if (tOc == 0 && tRoad < 0.08f && tH < Eco.SnowlineNoFloraY && tH > hC + 0.25f &&
                                        (tBio == BiomeIdV6.ReturnValley || tBio == BiomeIdV6.TemperateValley || tBio == BiomeIdV6.OvergrownJungle))
                                    {
                                        float ts = math.lerp(0.60f, 0.96f, ((h >> 20) & 0x0Fu) * (1.0f / 15.0f));
                                        OutShrubLush[cShrubLush++] = new TerrainPropInstance
                                        {
                                            PositionWS = new float3(OriginOffset.x + tx, OriginOffset.y + tH - 0.14f, OriginOffset.z + tz),
                                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(((h >> 12) & 0xFFu) * (6.2831853f / 256.0f))),
                                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(ts * 1.18f, ts * 0.72f),
                                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(ts * 1.18f, 0, TerrainPropPackV6.KindFlagScatter),
                                            VisualPack = TerrainPropPackV6.PackVisual(tBio, 6, (byte)((h >> 24) & 0xFFu), 255),
                                            AuxMeta = TerrainPropPackV6.PackAux(6, 0, TerrainPropPackV6.KindFlagScatter),
                                        };
                                    }
                                }
                            }
                            // 下坡脚半埋碎石裙收口
                            if (cScreeA < OutScreeA.Length && (((h >> 10) & 0xFFu) * (1.0f / 255.0f)) < math.min(0.88f, cbRubbleDens * 0.56f))
                            {
                                float fx = wx - upDir.x * 1.65f;
                                float fz = wz - upDir.y * 1.65f;
                                if (fx >= minWx && fx < maxWx && fz >= minWz && fz < maxWz)
                                {
                                    float fH = TerrainV6ContinuousField.EvaluatePointCore(
                                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                        fx, fz, out _, out float fRoad, out _, out _, out byte fBio, out _, out byte fOc, out _, out _, out _);
                                    if (fOc == 0 && fRoad < 0.10f && fH >= WaterY - 0.06f && fH < hC - 0.15f)
                                    {
                                        float fs = math.lerp(0.82f, 1.44f, ((h >> 18) & 0x0Fu) * (1.0f / 15.0f));
                                        OutScreeA[cScreeA++] = new TerrainPropInstance
                                        {
                                            PositionWS = new float3(OriginOffset.x + fx, OriginOffset.y + fH - 0.12f * fs, OriginOffset.z + fz),
                                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(((h >> 16) & 0xFFu) * (6.2831853f / 256.0f))),
                                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(fs, fs * 0.85f),
                                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(fs, 0, TerrainPropPackV6.KindFlagHero),
                                            VisualPack = TerrainPropPackV6.PackVisual(fBio, 0, (byte)((h >> 24) & 0xFFu), 255),
                                            AuxMeta = TerrainPropPackV6.PackAux(0, 0, TerrainPropPackV6.KindFlagHero),
                                        };
                                    }
                                }
                            }
                        }

                        // 旱地/坡肩稀疏枯枝灌木 ShrubDry（variant=7，严格遵守 ECO-R16 雪线/陡岩绝生门禁）
                        bool floraAllowedDry = !TerrainEcologyField.IsInSnowOrSteepNoFloraZone(hC, slopeDeg, snowHere, in Eco);
                        if (floraAllowedDry && cShrubDry < OutShrubDry.Length && bareMask > 0.28f && (((h >> 22) & 0xFFu) * (1.0f / 255.0f)) < 0.24f)
                        {
                            float dSc = math.lerp(0.68f, 1.18f, ((h >> 12) & 0x0Fu) * (1.0f / 15.0f));
                            float dYaw = ((h >> 16) & 0xFFu) * (6.2831853f / 256.0f);
                            OutShrubDry[cShrubDry++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx + 0.65f, OriginOffset.y + hC - 0.05f, OriginOffset.z + wz - 0.45f),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(dYaw)),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(dSc, dSc),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(dSc, 0, TerrainPropPackV6.KindFlagScatter),
                                VisualPack = TerrainPropPackV6.PackVisual(biome, 7, (byte)((h >> 24) & 0xFFu), 255),
                                AuxMeta = TerrainPropPackV6.PackAux(7, 0, TerrainPropPackV6.KindFlagScatter),
                            };
                        }
                    }
                    else if (cShrubLush < OutShrubLush.Length && handM >= 0.42f && handM <= 2.40f && slopeDeg < 22.0f &&
                             hC < Eco.SnowlineNoFloraY && (((h >> 18) & 0xFFu) * (1.0f / 255.0f)) < 0.14f)
                    {
                        // ECO-R13 开阔草原留白门控：仅在水岸/古河槽/坡缘等锚点附近少量点缀野灌木，保持开阔地清爽留白
                        float edgeSig = math.saturate(math.max(riverProx01, paleo01));
                        float wsKeep = TerrainEcologyField.EvaluateCompositionWhitespaceGate(iSeed, new float2(wx, wz), edgeSig, in Eco);
                        if ((((h >> 12) & 0xFFu) * (1.0f / 255.0f)) > wsKeep) continue;

                        float lSc = math.lerp(0.64f, 1.12f, ((h >> 10) & 0x0Fu) * (1.0f / 15.0f));
                        float lYaw = ((h >> 14) & 0xFFu) * (6.2831853f / 256.0f);
                        OutShrubLush[cShrubLush++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.05f, OriginOffset.z + wz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(lYaw)),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(lSc, lSc * 0.94f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(lSc, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(biome, 6, (byte)((h >> 24) & 0xFFu), 255),
                            AuxMeta = TerrainPropPackV6.PackAux(6, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }
                }
            }

            // ── 4. ECO-R16 多态复合山体岩群（4 套差异化地质拼搭配方：阶梯断层崖群 / 错落多脊岩峰 / 斜倾层岩叠台 / 荒原风蚀乱石丘）──
            // 每组 = 1 核 + 3~5 块不同形态/不同倾角/不等比缩放/高低错落的咬合副岩 + 顺坡重力碎石裙，全部做 4 向 minRimH 严格深埋防悬空；
            // 荒原/红岩中低坡（<21m）严禁放雪山主峰岩，改铺贴合山脊走向的多态风化岩群。
            float cragDens = math.clamp(Eco.CragArmorClusterDensity > 0.01f ? Eco.CragArmorClusterDensity : 1.00f, 0.30f, 1.60f);
            if (cragDens > 0.05f && (TileX & 1) == 0 && (TileZ & 1) == 0)
            {
                var cragZones = new NativeList<int>(32, Allocator.Temp);
                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Zones, in BucketRanges, in BucketZoneIndices,
                    (int)math.floor(minWx - 26f), (int)math.floor(minWz - 26f),
                    (int)math.ceil(minWx + TileSize * 2f + 26f), (int)math.ceil(minWz + TileSize * 2f + 26f),
                    ref cragZones);
                NativeArray<int> cragZonesArr = cragZones.AsArray();

                float bestH = -1e6f;
                float bestX = 0f, bestZ = 0f;
                bool foundPeak = false;
                const int scanN = 5;
                float scanStep = (TileSize * 2.0f) / scanN;
                for (int sz = 0; sz < scanN; sz++)
                {
                    for (int sx = 0; sx < scanN; sx++)
                    {
                        float px = minWx + (sx + 0.5f) * scanStep;
                        float pz = minWz + (sz + 0.5f) * scanStep;
                        float pdx = px - Planet.CoreX;
                        float pdz = pz - Planet.CoreY;
                        if (pdx * pdx + pdz * pdz < 72.0f * 72.0f) continue;

                        float ph = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides,
                            px, pz, out _, out float pRoad, out _, out float pPad, out byte pBiome, out _, out byte pOc, out _, out _, out _);
                        float minPeakH = (pBiome == BiomeIdV6.WastelandFringe || pBiome == BiomeIdV6.RedRockDesert || pBiome == BiomeIdV6.OvergrownJungle) ? 11.0f : 12.2f;
                        if (pOc != 0 || pRoad > 0.04f || pPad > 0.04f || ph < minPeakH) continue;
                        if (ph > bestH)
                        {
                            bestH = ph;
                            bestX = px;
                            bestZ = pz;
                            foundPeak = true;
                        }
                    }
                }

                if (foundPeak)
                {
                    float cNrmH = TerrainV6EcologySampler.EvaluateWithNormalAndCurv(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides,
                        bestX, bestZ, 2.5f,
                        out float3 cNrm, out _, out _, out float cRoad, out float cPad, out byte cBiome, out byte cOc, out _, out _);
                    if (cOc == 0 && cRoad < 0.04f && cPad < 0.04f)
                    {
                        TerrainEcologyField.ComputeSlopeAndAspect(cNrm, out float cSlopeDeg, out _, out _);
                        TerrainV6EcologySampler.EvaluateRoadRiverContext(
                            PlanetSeed, in Zones, in cragZonesArr, bestX, bestZ, cNrmH - WaterY,
                            out float cRoadDist, out float cRoadHW, out _, out _, out float cRiverProx, out _, out _);
                        if (cRoadDist > cRoadHW + 20.0f && cRiverProx < 0.12f && (cNrmH >= 14.2f || cSlopeDeg >= 15.0f))
                        {
                            uint ch = FastNoiseLite.HashUint(unchecked((uint)TileX), unchecked((uint)TileZ), 0x43524147u, PlanetSeed);
                            float randYaw = ((ch >> 16) & 0xFFu) * (6.2831853f / 256.0f);
                            float cRoll = ((ch >> 24) & 0xFFu) * (1.0f / 255.0f);
                            float recipeRoll = ((ch >> 8) & 0xFFu) * (1.0f / 255.0f);
                            byte cWear = (byte)((ch >> 12) & 0xFFu);

                            // 顺山脊走向对齐主轴（垂直于坡面梯度），坡缓时自然回退哈希朝向
                            float nXzSq = cNrm.x * cNrm.x + cNrm.z * cNrm.z;
                            float ridgeYaw = (nXzSq > 0.015f)
                                ? (math.atan2(-cNrm.x, cNrm.z) + (cRoll - 0.5f) * 0.55f)
                                : randYaw;

                            bool isAridBiome = cBiome == BiomeIdV6.WastelandFringe
                                               || cBiome == BiomeIdV6.RedRockDesert
                                               || cBiome == BiomeIdV6.SedimentLake;
                            bool isAridLowMid = isAridBiome && cNrmH < 21.0f;

                            // 0=阶梯断层崖群, 1=错落多脊岩峰, 2=斜倾层岩叠台, 3=荒原风蚀乱石丘
                            int recipeId;
                            if (isAridLowMid)
                            {
                                // 荒原/红岩中低坡严禁大号雪山主峰岩：风蚀乱石丘 / 阶梯断层崖 / 斜倾层岩叠台三系轮换
                                recipeId = recipeRoll < 0.46f ? 3 : (recipeRoll < 0.78f ? 0 : 2);
                            }
                            else if (cNrmH >= 15.2f && !isAridBiome)
                            {
                                recipeId = recipeRoll < 0.42f ? 1 : (recipeRoll < 0.72f ? 0 : 2);
                            }
                            else
                            {
                                recipeId = recipeRoll < 0.38f ? 0 : (recipeRoll < 0.72f ? 2 : 3);
                            }

                            // ── (1) 核心主岩（严格 4 向 minRimH 深埋 + 不等比缩放 + 地质微倾）──
                            int coreKind;
                            float coreScX, coreScY, coreScZ, coreFootR;
                            float corePitchDeg, coreRollDeg;
                            float scU = ((ch >> 20) & 0x0Fu) * (1.0f / 15.0f);
                            float scV = ((ch >> 4) & 0x0Fu) * (1.0f / 15.0f);

                            if (recipeId == 0)
                            {
                                coreKind = 3; // SteppedTerrace
                                coreScX = math.lerp(0.84f, 1.12f, scU);
                                coreScZ = math.lerp(0.78f, 1.04f, scV);
                                coreScY = math.lerp(0.72f, 0.94f, cRoll);
                                coreFootR = 9.0f * math.max(coreScX, coreScZ);
                                corePitchDeg = (scU - 0.5f) * 7.0f;
                                coreRollDeg = (scV - 0.5f) * 7.0f;
                            }
                            else if (recipeId == 1)
                            {
                                // 高山多脊配方：优先 TwinSpire，或紧凑化 PeakA/PeakB，不再放巨无霸孤块
                                if (cRoll < 0.48f || cNrmH < 16.5f)
                                {
                                    coreKind = 5; // TwinSpire
                                    coreScX = math.lerp(0.84f, 1.10f, scU);
                                    coreScZ = math.lerp(0.78f, 1.02f, scV);
                                    coreScY = math.lerp(0.78f, 1.00f, cRoll);
                                    coreFootR = 8.8f * math.max(coreScX, coreScZ);
                                }
                                else
                                {
                                    coreKind = ((ch & 1u) == 0u) ? 0 : 1; // CragPeakA / CragPeakB（紧凑尺度）
                                    coreScX = math.lerp(0.62f, 0.80f, scU);
                                    coreScZ = math.lerp(0.56f, 0.74f, scV);
                                    coreScY = math.lerp(0.56f, 0.74f, cRoll);
                                    coreFootR = 11.0f * math.max(coreScX, coreScZ);
                                }
                                corePitchDeg = (scU - 0.5f) * 8.0f;
                                coreRollDeg = (scV - 0.5f) * 8.0f;
                            }
                            else if (recipeId == 2)
                            {
                                coreKind = 4; // TiltedSlab
                                coreScX = math.lerp(0.88f, 1.16f, scU);
                                coreScZ = math.lerp(0.76f, 1.02f, scV);
                                coreScY = math.lerp(0.76f, 1.00f, cRoll);
                                coreFootR = 9.0f * math.max(coreScX, coreScZ);
                                corePitchDeg = math.lerp(-11.0f, 11.0f, scU);
                                coreRollDeg = (scV - 0.5f) * 9.0f;
                            }
                            else
                            {
                                coreKind = 6; // ErodedPillar（荒原风蚀乱石丘核心）
                                coreScX = math.lerp(0.88f, 1.14f, scU);
                                coreScZ = math.lerp(0.80f, 1.06f, scV);
                                coreScY = math.lerp(0.74f, 0.96f, cRoll);
                                coreFootR = 7.8f * math.max(coreScX, coreScZ);
                                corePitchDeg = (scU - 0.5f) * 8.0f;
                                coreRollDeg = (scV - 0.5f) * 8.0f;
                            }

                            float coreBaseY = ComputeSafeCragBaseY(
                                in cragZonesArr, bestX, bestZ, cNrmH, coreFootR, coreScY, coreKind <= 2);
                            quaternion qCore = math.mul(
                                quaternion.RotateY(ridgeYaw),
                                quaternion.EulerXYZ(math.radians(corePitchDeg), 0f, math.radians(coreRollDeg)));

                            var coreInst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + bestX, OriginOffset.y + coreBaseY, OriginOffset.z + bestZ),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(qCore),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(coreScX, coreScY),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(coreScZ, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(cBiome, 10, cWear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(10 + coreKind), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            EmitCragSlot(coreKind, in coreInst,
                                ref cCragA, ref cCragB, ref cCragSpur,
                                ref cCragTerrace, ref cCragSlab, ref cCragTwin, ref cCragPillar, ref cCragButtress);

                            // ── (2) 3~5 块不同形态/不同倾角/不等比缩放/高低错落的咬合副岩（全部 4 向 minRimH 深埋）──
                            int subCount = cragDens >= 0.90f ? 5 : (cragDens >= 0.60f ? 4 : 3);
                            for (int si = 0; si < subCount; si++)
                            {
                                uint sh = FastNoiseLite.HashUint(ch, (uint)(si * 37 + recipeId * 13 + 7), 0x53484C44u, PlanetSeed);
                                float u0 = (sh & 0xFFu) * (1.0f / 255.0f);
                                float u1 = ((sh >> 8) & 0xFFu) * (1.0f / 255.0f);
                                float u2 = ((sh >> 16) & 0xFFu) * (1.0f / 255.0f);
                                byte subWear = (byte)((sh >> 24) & 0xFFu);

                                int subKind;
                                float relAng;
                                float distMin, distMax;
                                float sxMin, sxMax, szMin, szMax, syMin, syMax;
                                float yawOff;
                                float tiltMaxDeg = 11.0f;

                                if (recipeId == 0)
                                {
                                    // 配方 0：阶梯断层崖群（斜板护翼 + 延展岩棱 + 断裂护肩 + 风蚀墩 + 低阶副台）
                                    if (si == 0)      { subKind = 4; relAng = 0.25f;  distMin = 6.8f; distMax = 9.8f;  sxMin = 0.64f; sxMax = 0.84f; szMin = 0.56f; szMax = 0.76f; syMin = 0.58f; syMax = 0.78f; yawOff = 0.35f; }
                                    else if (si == 1) { subKind = 2; relAng = 3.10f;  distMin = 7.4f; distMax = 11.2f; sxMin = 0.54f; sxMax = 0.72f; szMin = 0.46f; szMax = 0.64f; syMin = 0.42f; syMax = 0.58f; yawOff = 0.15f; }
                                    else if (si == 2) { subKind = 7; relAng = 1.48f;  distMin = 5.4f; distMax = 8.4f;  sxMin = 0.68f; sxMax = 0.94f; szMin = 0.60f; szMax = 0.84f; syMin = 0.56f; syMax = 0.78f; yawOff = 0.85f; }
                                    else if (si == 3) { subKind = 6; relAng = -1.52f; distMin = 6.2f; distMax = 9.6f;  sxMin = 0.54f; sxMax = 0.74f; szMin = 0.50f; szMax = 0.70f; syMin = 0.50f; syMax = 0.70f; yawOff = -0.60f; }
                                    else              { subKind = 3; relAng = 2.40f;  distMin = 8.8f; distMax = 12.6f; sxMin = 0.48f; sxMax = 0.66f; szMin = 0.46f; szMax = 0.64f; syMin = 0.42f; syMax = 0.58f; yawOff = 1.10f; }
                                }
                                else if (recipeId == 1)
                                {
                                    // 配方 1：错落多脊岩峰（次峻峰 + 斜翼岩板 + 阶梯断崖肩 + 山脊岩棱 + 前脚岩垛）
                                    if (si == 0)      { subKind = 5; relAng = 0.42f;  distMin = 7.4f; distMax = 11.0f; sxMin = 0.62f; sxMax = 0.82f; szMin = 0.56f; szMax = 0.76f; syMin = 0.58f; syMax = 0.78f; yawOff = 0.40f; }
                                    else if (si == 1) { subKind = 4; relAng = -1.28f; distMin = 6.4f; distMax = 9.8f;  sxMin = 0.64f; sxMax = 0.86f; szMin = 0.56f; szMax = 0.74f; syMin = 0.58f; syMax = 0.80f; yawOff = -0.25f; tiltMaxDeg = 13.0f; }
                                    else if (si == 2) { subKind = 3; relAng = 2.08f;  distMin = 7.0f; distMax = 10.6f; sxMin = 0.56f; sxMax = 0.76f; szMin = 0.52f; szMax = 0.72f; syMin = 0.50f; syMax = 0.68f; yawOff = 0.90f; }
                                    else if (si == 3) { subKind = 2; relAng = -2.85f; distMin = 7.8f; distMax = 11.8f; sxMin = 0.52f; sxMax = 0.70f; szMin = 0.44f; szMax = 0.62f; syMin = 0.44f; syMax = 0.60f; yawOff = 0.20f; }
                                    else              { subKind = 7; relAng = -2.15f; distMin = 5.6f; distMax = 8.8f;  sxMin = 0.64f; sxMax = 0.88f; szMin = 0.56f; szMax = 0.80f; syMin = 0.52f; syMax = 0.72f; yawOff = -1.10f; }
                                }
                                else if (recipeId == 2)
                                {
                                    // 配方 2：斜倾层岩叠台（二阶叠板 + 阶梯基台 + 断裂护肩 + 山脊岩棱 + 错位侧墩）
                                    if (si == 0)      { subKind = 4; relAng = 0.58f;  distMin = 6.2f; distMax = 9.4f;  sxMin = 0.64f; sxMax = 0.84f; szMin = 0.56f; szMax = 0.76f; syMin = 0.56f; syMax = 0.76f; yawOff = 0.28f; tiltMaxDeg = 13.0f; }
                                    else if (si == 1) { subKind = 3; relAng = -1.60f; distMin = 6.8f; distMax = 10.2f; sxMin = 0.60f; sxMax = 0.80f; szMin = 0.54f; szMax = 0.74f; syMin = 0.52f; syMax = 0.70f; yawOff = -0.75f; }
                                    else if (si == 2) { subKind = 7; relAng = 1.92f;  distMin = 5.4f; distMax = 8.4f;  sxMin = 0.70f; sxMax = 0.94f; szMin = 0.60f; szMax = 0.84f; syMin = 0.54f; syMax = 0.74f; yawOff = 1.25f; }
                                    else if (si == 3) { subKind = 2; relAng = 3.25f;  distMin = 7.6f; distMax = 11.4f; sxMin = 0.52f; sxMax = 0.70f; szMin = 0.46f; szMax = 0.64f; syMin = 0.42f; syMax = 0.58f; yawOff = -0.18f; }
                                    else              { subKind = isAridLowMid ? 6 : 5; relAng = -2.48f; distMin = 7.8f; distMax = 11.6f; sxMin = 0.48f; sxMax = 0.66f; szMin = 0.46f; szMax = 0.64f; syMin = 0.46f; syMax = 0.64f; yawOff = 0.70f; }
                                }
                                else
                                {
                                    // 配方 3：荒原风蚀乱石丘（阶梯风化台 + 斜倾砂岩板 + 断裂护肩垛 + 矮风化岩棱 + 次级风蚀柱）
                                    if (si == 0)      { subKind = 3; relAng = 0.52f;  distMin = 6.0f; distMax = 9.2f;  sxMin = 0.64f; sxMax = 0.86f; szMin = 0.58f; szMax = 0.78f; syMin = 0.52f; syMax = 0.72f; yawOff = 0.65f; }
                                    else if (si == 1) { subKind = 4; relAng = -1.32f; distMin = 6.4f; distMax = 9.8f;  sxMin = 0.64f; sxMax = 0.86f; szMin = 0.54f; szMax = 0.74f; syMin = 0.54f; syMax = 0.74f; yawOff = -0.30f; tiltMaxDeg = 12.0f; }
                                    else if (si == 2) { subKind = 7; relAng = 2.02f;  distMin = 5.0f; distMax = 8.0f;  sxMin = 0.72f; sxMax = 0.98f; szMin = 0.62f; szMax = 0.86f; syMin = 0.54f; syMax = 0.76f; yawOff = 1.40f; }
                                    else if (si == 3) { subKind = 2; relAng = -2.92f; distMin = 7.2f; distMax = 10.8f; sxMin = 0.50f; sxMax = 0.68f; szMin = 0.44f; szMax = 0.60f; syMin = 0.38f; syMax = 0.54f; yawOff = 0.22f; }
                                    else              { subKind = 6; relAng = -2.35f; distMin = 7.4f; distMax = 11.2f; sxMin = 0.52f; sxMax = 0.70f; szMin = 0.48f; szMax = 0.66f; syMin = 0.46f; syMax = 0.66f; yawOff = -0.95f; }
                                }

                                float sAng = ridgeYaw + relAng + (u0 - 0.5f) * 0.46f;
                                float sDist = math.lerp(distMin, distMax, u1);
                                math.sincos(sAng, out float sa, out float ca);
                                float sx = bestX + ca * sDist;
                                float sz = bestZ + sa * sDist;

                                float sH = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides,
                                    sx, sz, out _, out float sRd, out _, out float sPd, out byte sBi, out _, out byte sOc, out _, out _, out _);
                                if (sOc != 0 || sRd > 0.06f || sPd > 0.06f || sH < 8.0f) continue;

                                float subScX = math.lerp(sxMin, sxMax, u2);
                                float subScZ = math.lerp(szMin, szMax, u0);
                                float subScY = math.lerp(syMin, syMax, u1);
                                float subBaseFoot = (subKind <= 2) ? 9.5f : ((subKind == 7) ? 6.5f : 7.8f);
                                float subFootR = subBaseFoot * math.max(subScX, subScZ);

                                float subBaseY = ComputeSafeCragBaseY(
                                    in cragZonesArr, sx, sz, sH, subFootR, subScY, subKind <= 2);

                                float subYaw = ridgeYaw + yawOff + (u2 - 0.5f) * 0.75f;
                                float subPitch = (u0 - 0.5f) * 2.0f * tiltMaxDeg;
                                float subRoll = (u1 - 0.5f) * 2.0f * tiltMaxDeg;
                                quaternion qSub = math.mul(
                                    quaternion.RotateY(subYaw),
                                    quaternion.EulerXYZ(math.radians(subPitch), 0f, math.radians(subRoll)));

                                var subInst = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + sx, OriginOffset.y + subBaseY, OriginOffset.z + sz),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qSub),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(subScX, subScY),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(subScZ, 0, TerrainPropPackV6.KindFlagHero),
                                    VisualPack = TerrainPropPackV6.PackVisual(sBi, 10, subWear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux((ushort)(10 + subKind), 0, TerrainPropPackV6.KindFlagHero),
                                };
                                EmitCragSlot(subKind, in subInst,
                                    ref cCragA, ref cCragB, ref cCragSpur,
                                    ref cCragTerrace, ref cCragSlab, ref cCragTwin, ref cCragPillar, ref cCragButtress);
                            }

                            // ── (3) 顺坡重力碎石裙（沿下坡与侧翼 7~17m 反粒序散落角砾岩簇，让山体自然过渡到地表）──
                            float2 downPeak = math.normalizesafe(new float2(cNrm.x, cNrm.z), new float2(1f, 0f));
                            float downPeakYaw = math.atan2(downPeak.y, downPeak.x);
                            int fanRocks = math.clamp((int)math.round(6.5f * cragDens), 4, 8);
                            for (int fi = 0; fi < fanRocks; fi++)
                            {
                                uint fh = FastNoiseLite.HashUint(ch, (uint)(fi * 19 + 11), 0x4352464Eu, PlanetSeed);
                                float fu = ((fh >> 16) & 0xFFu) * (1.0f / 255.0f);
                                // 前 60% 聚焦顺坡重力扇区，后 40% 绕侧翼坡脚收边
                                float spread = (fi < 4) ? 1.85f : 5.40f;
                                float fAng = downPeakYaw + ((((fh >> 8) & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * spread;
                                float fDist = math.lerp(7.2f, 17.5f, fu);
                                math.sincos(fAng, out float fsa, out float fca);
                                float fx = bestX + fca * fDist;
                                float fz = bestZ + fsa * fDist;
                                float fH = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides,
                                    fx, fz, out _, out float fRd, out _, out float fPd, out byte fBi, out _, out byte fOc, out _, out _, out _);
                                if (fOc != 0 || fRd > 0.08f || fPd > 0.08f) continue;
                                // 反粒序：远离峰核坡脚处石块略大
                                float fSc = math.lerp(1.05f, 1.95f, math.saturate(fu * 0.65f + (((fh >> 20) & 0x0Fu) * (0.35f / 15.0f))));
                                var fInst = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + fx, OriginOffset.y + fH - 0.18f * fSc, OriginOffset.z + fz),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(fAng + fu * 2.1f)),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(fSc, fSc * math.lerp(0.75f, 0.96f, fu)),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(fSc * math.lerp(0.85f, 1.15f, fu), 0, TerrainPropPackV6.KindFlagHero),
                                    VisualPack = TerrainPropPackV6.PackVisual(fBi, (byte)(fi & 1), (byte)((fh >> 24) & 0xFFu), 255),
                                    AuxMeta = TerrainPropPackV6.PackAux((ushort)(fi & 1), 0, TerrainPropPackV6.KindFlagHero),
                                };
                                if ((fi & 1) == 0) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = fInst; }
                                else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = fInst; }
                            }
                        }
                    }
                }
                cragZones.Dispose();
            }

            // ── 5. ECO-R19 路弯 / 岔口 / 桥头 / 废墟缘 / 坡顶视野口 故事引导点缀（<3%、不挡路、禁雪线） ──
            if (Eco.RoadsideStoryDensity > 0.01f)
            {
                var stories = new NativeList<EcoStoryPropPlacement>(16, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicRoadsideStoryPropsForRegion(
                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides, in Eco,
                    minWx, minWz, maxWx, maxWz, ref stories);
                for (int si = 0; si < stories.Length; si++)
                {
                    EcoStoryPropPlacement sp = stories[si];
                    var sInst = new TerrainPropInstance
                    {
                        PositionWS = new float3(OriginOffset.x + sp.PositionWS.x, OriginOffset.y + sp.PositionWS.y, OriginOffset.z + sp.PositionWS.z),
                        RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(sp.YawDeg))),
                        ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sp.ScaleXZ, sp.ScaleY),
                        ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sp.ScaleXZ, 0, TerrainPropPackV6.KindFlagScatter),
                        VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.TemperateValley, sp.StoryKind, sp.WearSeed, 255),
                        AuxMeta = TerrainPropPackV6.PackAux(sp.StoryKind, 0, TerrainPropPackV6.KindFlagScatter),
                    };
                    switch (sp.StoryKind)
                    {
                        case 1: if (cStoryWall < OutStoryStoneWall.Length) OutStoryStoneWall[cStoryWall++] = sInst; break;
                        case 2: if (cStorySign < OutStorySignpost.Length) OutStorySignpost[cStorySign++] = sInst; break;
                        case 3: if (cStoryBollard < OutStoryBridgeBollard.Length) OutStoryBridgeBollard[cStoryBollard++] = sInst; break;
                        default: if (cStoryFence < OutStoryWoodFence.Length) OutStoryWoodFence[cStoryFence++] = sInst; break;
                    }
                }
                stories.Dispose();
            }

            // ── 6. 独立后置非草原多生态 3D 植被、专属结构件与废土碎石扩展（严格隔离，0 影响 Biome 0/9 与 meadowW>=0.16f 草原） ──
            int cBasalt = 0, cQuartz = 0, cIceCliff = 0, cIcicle = 0, cCommTower = 0;
            int cViaduct = 0, cMegapipe = 0, cSilo = 0, cShale = 0, cSulfur = 0;
            EmitNonPrairieBiomeEcoProps(
                minWx, minWz, maxWx, maxWz, iSeed, windDir, in sortedArr,
                ref cOak, ref cPine, ref cSnag, ref cLog, ref cStump,
                ref cScreeA, ref cScreeB, ref cUmbrella, ref cSlender,
                ref cShrubLush, ref cShrubDry, ref cVine,
                ref cBasalt, ref cQuartz, ref cIceCliff, ref cIcicle, ref cCommTower,
                ref cViaduct, ref cMegapipe, ref cSilo, ref cShale, ref cSulfur);

            OutCounts[0] = cOak;
            OutCounts[1] = cBirch;
            OutCounts[2] = cWillow;
            OutCounts[3] = cPine;
            OutCounts[4] = cSnag;
            OutCounts[5] = cLog;
            OutCounts[6] = cStump;
            OutCounts[7] = cCbStraight;
            OutCounts[8] = cCbCurve;
            OutCounts[9] = cCbEnd;
            OutCounts[10] = cCbFan;
            OutCounts[11] = cScreeA;
            OutCounts[12] = cScreeB;
            OutCounts[13] = cCobCoarse;
            OutCounts[14] = cCobFine;
            OutCounts[15] = cUmbrella;
            OutCounts[16] = cSlender;
            OutCounts[17] = cBlossom;
            OutCounts[18] = cHalfDead;
            OutCounts[19] = cShrubLush;
            OutCounts[20] = cShrubDry;
            OutCounts[21] = cVine;
            OutCounts[22] = cCragA;
            OutCounts[23] = cCragB;
            OutCounts[24] = cCragSpur;
            OutCounts[25] = cStoryFence;
            OutCounts[26] = cStoryWall;
            OutCounts[27] = cStorySign;
            OutCounts[28] = cStoryBollard;
            if (OutCounts.Length >= 39)
            {
                OutCounts[29] = cBasalt;
                OutCounts[30] = cQuartz;
                OutCounts[31] = cIceCliff;
                OutCounts[32] = cIcicle;
                OutCounts[33] = cCommTower;
                OutCounts[34] = cViaduct;
                OutCounts[35] = cMegapipe;
                OutCounts[36] = cSilo;
                OutCounts[37] = cShale;
                OutCounts[38] = cSulfur;
            }
            if (OutCounts.Length >= 44)
            {
                OutCounts[39] = cCragTerrace;
                OutCounts[40] = cCragSlab;
                OutCounts[41] = cCragTwin;
                OutCounts[42] = cCragPillar;
                OutCounts[43] = cCragButtress;
            }

            localZones.Dispose();
        }

        private float ComputeSafeCragBaseY(
            in NativeArray<int> cragZonesArr,
            float px,
            float pz,
            float centerH,
            float footR,
            float scY,
            bool isLegacyLargeCrag)
        {
            float r = math.clamp(footR, 4.0f, 13.0f);
            float hE = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, px + r, pz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hW = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, px - r, pz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hN = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, px, pz + r, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hS = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, px, pz - r, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float minRimH = math.min(math.min(hE, hW), math.min(hN, hS));
            float rimDrop = math.max(0f, centerH - minRimH);
            if (isLegacyLargeCrag)
            {
                return math.min(centerH - 2.6f * scY, minRimH + math.min(5.2f * scY, 0.35f * rimDrop + 2.4f * scY));
            }
            return math.min(centerH - 0.85f * scY, minRimH + math.min(2.8f * scY, 0.42f * rimDrop + 1.35f * scY));
        }

        private void EmitCragSlot(
            int kind,
            in TerrainPropInstance inst,
            ref int cPeakA,
            ref int cPeakB,
            ref int cSpur,
            ref int cTerrace,
            ref int cSlab,
            ref int cTwin,
            ref int cPillar,
            ref int cButtress)
        {
            switch (kind)
            {
                case 0: if (cPeakA < OutCragPeakA.Length) OutCragPeakA[cPeakA++] = inst; break;
                case 1: if (cPeakB < OutCragPeakB.Length) OutCragPeakB[cPeakB++] = inst; break;
                case 2: if (cSpur < OutCragRidgeSpur.Length) OutCragRidgeSpur[cSpur++] = inst; break;
                case 3: if (cTerrace < OutCragSteppedTerrace.Length) OutCragSteppedTerrace[cTerrace++] = inst; break;
                case 4: if (cSlab < OutCragTiltedSlab.Length) OutCragTiltedSlab[cSlab++] = inst; break;
                case 5: if (cTwin < OutCragTwinSpire.Length) OutCragTwinSpire[cTwin++] = inst; break;
                case 6: if (cPillar < OutCragErodedPillar.Length) OutCragErodedPillar[cPillar++] = inst; break;
                default: if (cButtress < OutCragFracturedButtress.Length) OutCragFracturedButtress[cButtress++] = inst; break;
            }
        }

        private void EmitNonPrairieBiomeEcoProps(
            float minWx,
            float minWz,
            float maxWx,
            float maxWz,
            int iSeed,
            float2 windDir,
            in NativeArray<int> sortedArr,
            ref int cOak,
            ref int cPine,
            ref int cSnag,
            ref int cLog,
            ref int cStump,
            ref int cScreeA,
            ref int cScreeB,
            ref int cUmbrella,
            ref int cSlender,
            ref int cShrubLush,
            ref int cShrubDry,
            ref int cVine,
            ref int cBasalt,
            ref int cQuartz,
            ref int cIceCliff,
            ref int cIcicle,
            ref int cCommTower,
            ref int cViaduct,
            ref int cMegapipe,
            ref int cSilo,
            ref int cShale,
            ref int cSulfur)
        {
            const float StepM = 4.0f;
            const int Cells = 8; // 32m / 4m = 8
            const float WaterY = TerrainV6Const.DefaultWaterLevelY;

            // ── 0. 宏观奇观骨架精准落位（对齐 biome-sim #37：PolarIcefield=10 冰川裂谷断桥铁塔 / RedRockDesert=11 巨型管线与圆形基座）──
            for (int zi = 0; zi < sortedArr.Length; zi++)
            {
                MacroZoneV6 z = Zones[sortedArr[zi]];
                if (z.Kind != MacroZoneKind.NaturalBiomePatch) continue;

                if (z.BiomeId == BiomeIdV6.PolarIcefield)
                {
                    float ang = (z.SubSeed & 0xFFu) * (math.PI / 256.0f);
                    math.sincos(ang, out float sa, out float ca);
                    float2 axX = new float2(ca, sa);
                    float2 axZ = new float2(-sa, ca);
                    float2 center = new float2(z.Ax, z.Ay);
                    float maxSpan = math.max(24.0f, z.Radius * 0.76f);

                    for (float rx = -maxSpan; rx <= maxSpan; rx += 5.6f)
                    {
                        for (int side = -1; side <= 1; side += 2)
                        {
                            float rz = side * 8.2f;
                            float2 wp = center + axX * rx + axZ * rz;
                            if (wp.x < minWx || wp.x >= maxWx || wp.y < minWz || wp.y >= maxWz) continue;

                            float rimH = TerrainV6ContinuousField.EvaluatePointCore(
                                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                                wp.x, wp.y, out _, out _, out _, out _, out byte bChk, out _, out _, out _, out _, out _);
                            if (bChk != BiomeIdV6.PolarIcefield) continue;

                            uint ih = FastNoiseLite.HashUint(unchecked((uint)(int)math.round(rx * 10f)), unchecked((uint)(side + 2)), 0x49434543u, PlanetSeed);
                            float2 toRift = -axZ * side;
                            quaternion qCliff = quaternion.LookRotationSafe(new float3(-toRift.x, 0f, -toRift.y), new float3(0f, 1f, 0f));
                            if (cIceCliff < OutIceCliffWall.Length)
                            {
                                OutIceCliffWall[cIceCliff++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + wp.x, OriginOffset.y + rimH + 0.35f, OriginOffset.z + wp.y),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qCliff),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(1.05f, 1.08f),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(1.05f, 0, TerrainPropPackV6.KindFlagHero),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.PolarIcefield, 1, (byte)(ih & 0xFFu), 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(31, 0, TerrainPropPackV6.KindFlagHero),
                                };
                            }
                            if (cIcicle < OutIcicleCascade.Length && ((ih >> 8) & 0xFFu) < 96u)
                            {
                                float2 icp = wp + toRift * 0.85f;
                                OutIcicleCascade[cIcicle++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + icp.x, OriginOffset.y + rimH + 0.25f, OriginOffset.z + icp.y),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qCliff),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(1.0f, math.lerp(0.85f, 1.15f, ((ih >> 16) & 0xFFu) / 255f)),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(1.0f, 0, TerrainPropPackV6.KindFlagHero),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.PolarIcefield, 2, (byte)((ih >> 12) & 0xFFu), 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(32, 0, TerrainPropPackV6.KindFlagHero),
                                };
                            }
                        }
                    }

                    quaternion qBridge = quaternion.LookRotationSafe(new float3(axZ.x, 0f, axZ.y), new float3(0f, 1f, 0f));
                    for (int bi = 0; bi < 3; bi++)
                    {
                        float bRz = bi == 0 ? -17.0f : (bi == 1 ? 17.0f : -2.0f);
                        float bRx = bi == 2 ? 2.0f : 0.0f;
                        float2 bp = center + axX * bRx + axZ * bRz;
                        if (bp.x < minWx || bp.x >= maxWx || bp.y < minWz || bp.y >= maxWz) continue;
                        if (cViaduct >= OutBrokenViaductSpan.Length) continue;
                        float bh = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                            bp.x, bp.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        quaternion qb = bi == 2 ? math.mul(qBridge, quaternion.EulerXYZ(0.28f, 0.14f, -0.18f)) : qBridge;
                        float yOff = bi == 2 ? -0.4f : -0.6f;
                        OutBrokenViaductSpan[cViaduct++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + bp.x, OriginOffset.y + bh + yOff, OriginOffset.z + bp.y),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(qb),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(1.0f, 1.0f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(1.0f, 0, TerrainPropPackV6.KindFlagHero),
                            VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.PolarIcefield, 3, (byte)(bi * 57), 255),
                            AuxMeta = TerrainPropPackV6.PackAux(34, 0, TerrainPropPackV6.KindFlagHero),
                        };
                    }

                    float2 tp = center + axX * 12.5f - axZ * 15.5f;
                    if (tp.x >= minWx && tp.x < maxWx && tp.y >= minWz && tp.y < maxWz && cCommTower < OutTiltedCommTower.Length)
                    {
                        float th = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                            tp.x, tp.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        OutTiltedCommTower[cCommTower++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + tp.x, OriginOffset.y + th - 0.85f, OriginOffset.z + tp.y),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(ang + 0.6f)),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(1.0f, 1.0f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(1.0f, 0, TerrainPropPackV6.KindFlagHero),
                            VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.PolarIcefield, 4, 88, 255),
                            AuxMeta = TerrainPropPackV6.PackAux(33, 0, TerrainPropPackV6.KindFlagHero),
                        };
                    }
                }
                else if (z.BiomeId == BiomeIdV6.RedRockDesert)
                {
                    float ang = (z.SubSeed & 0xFFu) * (math.PI / 256.0f);
                    math.sincos(ang, out float sa, out float ca);
                    float2 axX = new float2(ca, sa);
                    float2 axZ = new float2(-sa, ca);
                    float2 center = new float2(z.Ax, z.Ay);
                    float maxPipe = math.min(54.0f, z.Radius * 0.72f);

                    quaternion qPipe = quaternion.LookRotationSafe(new float3(axX.x, 0f, axX.y), new float3(0f, 1f, 0f));
                    quaternion qPipeRev = quaternion.LookRotationSafe(new float3(-axX.x, 0f, -axX.y), new float3(0f, 1f, 0f));
                    for (int side = -1; side <= 1; side += 2)
                    {
                        for (float d = 11.2f; d <= maxPipe; d += 10.2f)
                        {
                            float rz = side * d;
                            float2 pp = center + axZ * rz;
                            if (pp.x < minWx || pp.x >= maxWx || pp.y < minWz || pp.y >= maxWz) continue;
                            if (cMegapipe >= OutDesertMegapipeSpan.Length) continue;
                            float ph = TerrainV6ContinuousField.EvaluatePointCore(
                                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                                pp.x, pp.y, out _, out _, out _, out _, out byte pb, out _, out _, out _, out _, out _);
                            if (pb != BiomeIdV6.RedRockDesert) continue;
                            OutDesertMegapipeSpan[cMegapipe++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + pp.x, OriginOffset.y + ph - 0.35f, OriginOffset.z + pp.y),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(side < 0 ? qPipe : qPipeRev),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(1.0f, 1.0f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(1.0f, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.RedRockDesert, 1, (byte)(d * 3f), 255),
                                AuxMeta = TerrainPropPackV6.PackAux(35, 0, TerrainPropPackV6.KindFlagHero),
                            };
                        }
                    }

                    for (int si = 0; si < 2; si++)
                    {
                        float2 sp = center + axX * (si == 0 ? -18.0f : 20.0f) + axZ * (si == 0 ? 16.0f : -18.0f);
                        if (sp.x < minWx || sp.x >= maxWx || sp.y < minWz || sp.y >= maxWz) continue;
                        if (cSilo >= OutDesertSiloBase.Length) continue;
                        float sh = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                            sp.x, sp.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        OutDesertSiloBase[cSilo++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + sp.x, OriginOffset.y + sh - 0.65f, OriginOffset.z + sp.y),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(ang + si * 1.4f)),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(1.0f, 1.0f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(1.0f, 0, TerrainPropPackV6.KindFlagHero),
                            VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.RedRockDesert, 2, (byte)(si * 97 + 19), 255),
                            AuxMeta = TerrainPropPackV6.PackAux(36, 0, TerrainPropPackV6.KindFlagHero),
                        };
                    }
                }
            }

            // ── 1. 逐格非草原生态散布（严格排除 0/9 草原与 meadowW>=0.16f）──
            for (int cz = 0; cz < Cells; cz++)
            {
                int gz = TileZ * Cells + cz;
                for (int cx = 0; cx < Cells; cx++)
                {
                    int gx = TileX * Cells + cx;
                    uint h = FastNoiseLite.HashUint(unchecked((uint)gx), unchecked((uint)gz), 0x4E504550u, PlanetSeed);
                    float wx = minWx + (cx + 0.16f + ((h & 0xFFu) * (0.68f / 255.0f))) * StepM;
                    float wz = minWz + (cz + 0.16f + (((h >> 8) & 0xFFu) * (0.68f / 255.0f))) * StepM;

                    float dxCore = wx - Planet.CoreX;
                    float dzCore = wz - Planet.CoreY;
                    if (Planet.StartGuaranteeEnabled != 0 && (dxCore * dxCore + dzCore * dzCore) < 25.0f * 25.0f) continue;

                    float hC = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                        wx, wz,
                        out _, out float roadMask, out _, out float padMask, out byte biome, out _, out byte isOc,
                        out float jungleW, out float meadowW, out _);

                    if (biome == BiomeIdV6.ReturnValley || biome == BiomeIdV6.TemperateValley || meadowW >= 0.16f) continue;
                    if ((isOc != 0 && biome != BiomeIdV6.OceanShelf) || roadMask > 0.14f || padMask > 0.16f) continue;
                    if (hC < WaterY + 0.25f && biome != BiomeIdV6.SedimentLake && biome != BiomeIdV6.WhiteTideBeachhead) continue;

                    float hE = TerrainV6EcologySampler.EvaluateWithNormalAndCurv(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                        wx, wz, 1.0f,
                        out float3 nrm, out _, out _, out _, out _, out _, out _, out _, out _);
                    TerrainEcologyField.ComputeSlopeAndAspect(nrm, out float slopeDeg, out _, out _);
                    if (slopeDeg > 48.0f) continue;

                    if (biome != BiomeIdV6.PolarIcefield && biome != BiomeIdV6.RedRockDesert)
                    {
                        if (slopeDeg > 34.0f) continue;
                        float snowW = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(wx, wz), hE, nrm.y, in Eco);
                        if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(hE, slopeDeg, snowW, in Eco)) continue;
                    }

                    TerrainV6EcologySampler.EvaluateRoadRiverContext(
                        PlanetSeed, in Zones, in sortedArr, wx, wz, hC - WaterY,
                        out float roadDist, out float roadHW, out _, out _, out _, out _, out _);
                    bool clearForTree = roadDist >= roadHW + 2.2f && hC < 12.2f;

                    float roll0 = ((h >> 16) & 0xFFu) * (1.0f / 255.0f);
                    float roll1 = ((h >> 24) & 0xFFu) * (1.0f / 255.0f);
                    float yawDeg = ((h >> 12) & 0xFFu) * (360.0f / 256.0f);
                    byte wear = (byte)((h >> 20) & 0xFFu);

                    // ── 05 白潮滩头（仅揭示后命中）：霜白石英晶簇 + 苍白圆石（0 植被 0 锈 0 杂物）──
                    if (biome == BiomeIdV6.WhiteTideBeachhead)
                    {
                        if (cQuartz < OutQuartzCrystalCluster.Length && (slopeDeg > 9.0f || hC < WaterY + 1.35f) && roll0 < 0.24f)
                        {
                            float qSc = math.lerp(0.68f, 1.36f, roll1);
                            OutQuartzCrystalCluster[cQuartz++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.14f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(qSc, qSc * math.lerp(0.85f, 1.25f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(qSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.WhiteTideBeachhead, 1, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(30, 0, TerrainPropPackV6.KindFlagHero),
                            };
                        }
                        else if (roll0 > 0.78f)
                        {
                            float rSc = math.lerp(0.65f, 1.18f, roll1);
                            var rInst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.09f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(rSc, rSc * 0.85f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(rSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.WhiteTideBeachhead, (byte)(h & 1u), wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                            else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = rInst; }
                        }
                        continue;
                    }

                    // ── 06 极地冰原：温泉融雪岩碎石（0 植被）──
                    if (biome == BiomeIdV6.PolarIcefield)
                    {
                        if (slopeDeg > 14.0f && slopeDeg < 38.0f && roll0 < 0.22f)
                        {
                            float rSc = math.lerp(0.76f, 1.38f, roll1);
                            var rInst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.14f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(rSc, rSc * 0.86f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(rSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.PolarIcefield, (byte)(h & 1u), wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                            else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = rInst; }
                        }
                        continue;
                    }

                    // ── 08 风蚀红岩荒漠：红岩崖脚重力崩落碎石扇（0 植被 0 水）──
                    if (biome == BiomeIdV6.RedRockDesert)
                    {
                        if (slopeDeg > 14.0f && slopeDeg < 42.0f && roll0 < 0.36f)
                        {
                            float rSc = math.lerp(0.82f, 1.56f, roll1);
                            var rInst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.12f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(rSc, rSc * 0.86f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(rSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.RedRockDesert, (byte)(h & 1u), wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                            else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = rInst; }
                        }
                        continue;
                    }

                    // ── A. Biome 8 · 吞噬丛林（§6.5 高挑空稀疏巨木：16m 间距不堵主路，低矮蕨灌木与垂藤退守边缘） ──
                    if (biome == BiomeIdV6.OvergrownJungle)
                    {
                        float densBoost = math.saturate(0.45f + jungleW * 0.55f);
                        bool sparseGridHit = ((gx & 3) == 1) && ((gz & 3) == 1);
                        bool isEdgeOrHigh = slopeDeg >= 5.5f || hC >= WaterY + 0.90f;

                        if (clearForTree && sparseGridHit && (isEdgeOrHigh || roll0 < 0.35f) && slopeDeg < 28.0f && hC >= WaterY + 0.38f)
                        {
                            uint pick = (h >> 4) % 8u;
                            float scXZ = math.lerp(1.08f, 1.48f, roll1);
                            float scY = math.lerp(1.18f, 1.62f, ((h >> 10) & 0x0Fu) * (1.0f / 15.0f));
                            quaternion qRot = quaternion.RotateY(math.radians(yawDeg));

                            if (pick == 0u && cLog < OutNurseLog.Length)
                            {
                                float2 fallDir = math.normalizesafe(windDir * 0.65f + new float2(nrm.x, nrm.z) * 0.35f, windDir);
                                float logYaw = math.atan2(fallDir.x, fallDir.y) + (roll1 - 0.5f) * 0.9f;
                                OutNurseLog[cLog++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.06f, OriginOffset.z + wz),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(logYaw)),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ * 0.85f, scXZ * 0.85f),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ * 0.85f, 0, TerrainPropPackV6.KindFlagScatter),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 4, wear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(4, 0, TerrainPropPackV6.KindFlagScatter),
                                };
                            }
                            else if (pick <= 3u && cUmbrella < OutTreeUmbrella.Length)
                            {
                                OutTreeUmbrella[cUmbrella++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.16f, OriginOffset.z + wz),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qRot),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ, scY),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ, 0, TerrainPropPackV6.KindFlagScatter),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 0, wear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(0, 0, TerrainPropPackV6.KindFlagScatter),
                                };
                            }
                            else if (pick <= 5u && cOak < OutOak.Length)
                            {
                                OutOak[cOak++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.16f, OriginOffset.z + wz),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qRot),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ, scY),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ, 0, TerrainPropPackV6.KindFlagScatter),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 0, wear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(0, 0, TerrainPropPackV6.KindFlagScatter),
                                };
                            }
                            else if (cSlender < OutTreeSlenderTall.Length)
                            {
                                OutTreeSlenderTall[cSlender++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.16f, OriginOffset.z + wz),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(qRot),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ * 0.90f, scY * 1.12f),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ * 0.90f, 0, TerrainPropPackV6.KindFlagScatter),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 1, wear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(1, 0, TerrainPropPackV6.KindFlagScatter),
                                };
                            }

                            if (cVine < OutVineHanging.Length && roll1 < 0.72f)
                            {
                                float vAng = ((h >> 18) & 0xFFu) * (6.2831853f / 256.0f);
                                math.sincos(vAng, out float vsa, out float vca);
                                float vSc = math.lerp(0.88f, 1.40f, roll0);
                                OutVineHanging[cVine++] = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + wx + vca * 0.42f * scXZ, OriginOffset.y + hC + math.lerp(0.35f, 1.35f, roll1), OriginOffset.z + wz + vsa * 0.42f * scXZ),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(vAng + math.PI * 0.5f)),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(vSc * 0.80f, vSc),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(vSc * 0.80f, 0, TerrainPropPackV6.KindFlagScatter),
                                    VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 8, wear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(8, 0, TerrainPropPackV6.KindFlagScatter),
                                };
                            }
                        }

                        if (cShrubLush < OutShrubLush.Length && (isEdgeOrHigh ? roll0 < 0.46f * densBoost : roll0 < 0.16f * densBoost))
                        {
                            float sSc = math.lerp(0.72f, 1.28f, roll1);
                            OutShrubLush[cShrubLush++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.06f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sSc, sSc * math.lerp(0.76f, 1.08f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sSc, 0, TerrainPropPackV6.KindFlagScatter),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 6, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(6, 0, TerrainPropPackV6.KindFlagScatter),
                            };
                        }
                        if (cVine < OutVineHanging.Length && slopeDeg > 20.0f && roll0 < 0.45f)
                        {
                            OutVineHanging[cVine++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC + 0.65f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.atan2(nrm.x, nrm.z))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(0.88f, 1.22f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(0.88f, 0, TerrainPropPackV6.KindFlagScatter),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OvergrownJungle, 8, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(8, 0, TerrainPropPackV6.KindFlagScatter),
                            };
                        }
                        continue;
                    }

                    // ── B. Biome 7 · 外海陆架高地海岬 ──
                    if (biome == BiomeIdV6.OceanShelf)
                    {
                        if (hC < WaterY + 2.2f) continue;
                        if (slopeDeg > 12.0f && roll0 < 0.34f)
                        {
                            float sc = math.lerp(0.74f, 1.32f, roll1);
                            var rInst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.08f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, sc * 0.88f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OceanShelf, (byte)(h & 1u), wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                            else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = rInst; }
                        }
                        else if (clearForTree && hC >= WaterY + 2.6f && slopeDeg < 24.0f && roll0 > 0.84f && cPine < OutPine.Length)
                        {
                            float pSc = math.lerp(0.72f, 1.08f, roll1);
                            float2 tiltAxis = math.normalizesafe(new float3(-windDir.y, 0f, windDir.x).xz, new float2(0f, 1f));
                            quaternion qP = math.mul(
                                quaternion.AxisAngle(new float3(tiltAxis.x, 0f, tiltAxis.y), math.radians(6.5f)),
                                quaternion.RotateY(math.radians(yawDeg)));
                            OutPine[cPine++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.14f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(qP),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(pSc, pSc * math.lerp(0.92f, 1.12f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(pSc, 0, TerrainPropPackV6.KindFlagScatter),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.OceanShelf, 3, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(3, 0, TerrainPropPackV6.KindFlagScatter),
                            };
                        }
                        continue;
                    }

                    // ── C. 04 超频领地：玄武岩六棱柱簇紧贴陡峭裂隙 + 硫磺喷气锥（0 植被）──
                    if (biome == BiomeIdV6.HeatDeathDatacity)
                    {
                        if (slopeDeg >= 16.0f && cBasalt < OutBasaltHexCluster.Length && roll0 < 0.44f)
                        {
                            float bSc = math.lerp(0.82f, 1.38f, roll1);
                            OutBasaltHexCluster[cBasalt++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.45f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(bSc, bSc * math.lerp(0.82f, 1.25f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(bSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.HeatDeathDatacity, 1, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(29, 0, TerrainPropPackV6.KindFlagHero),
                            };
                        }
                        else if (slopeDeg < 14.0f && ((gx % 5) == 2) && ((gz % 5) == 2) && cSulfur < OutSulfurVentCone.Length && roll0 < 0.58f)
                        {
                            float sSc = math.lerp(0.76f, 1.22f, roll1);
                            OutSulfurVentCone[cSulfur++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.25f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sSc, sSc * math.lerp(0.88f, 1.20f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.HeatDeathDatacity, 3, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(38, 0, TerrainPropPackV6.KindFlagHero),
                            };
                        }
                        continue;
                    }

                    // ── D. 02 铸造领地：山脊与 20°~35° 岩肩吸附黑铁矿岩柱 + 山脚黑碎石扇（0 植被）──
                    if (biome == BiomeIdV6.FoundryOutpost)
                    {
                        if (slopeDeg >= 18.0f && slopeDeg <= 38.0f && cBasalt < OutBasaltHexCluster.Length && roll0 < 0.42f)
                        {
                            float bSc = math.lerp(0.78f, 1.32f, roll1);
                            OutBasaltHexCluster[cBasalt++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.42f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(bSc * 0.90f, bSc * math.lerp(1.05f, 1.48f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(bSc * 0.90f, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.FoundryOutpost, 2, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(29, 0, TerrainPropPackV6.KindFlagHero),
                            };
                        }
                        else if (slopeDeg >= 8.0f && roll0 > 0.68f)
                        {
                            float rSc = math.lerp(0.76f, 1.38f, roll1);
                            var rInst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.08f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(rSc, rSc * 0.88f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(rSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.FoundryOutpost, (byte)(h & 1u), wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                            };
                            if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                            else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = rInst; }
                        }
                        continue;
                    }

                    // ── E. 01 静默领地：城镇外统一地质倾角（~32°）倾斜片状黑页岩露头 + 极稀疏暗湿地莎草 ──
                    if (biome == BiomeIdV6.ShatteredCity)
                    {
                        if (padMask < 0.08f && roadMask < 0.08f && cShale < OutShaleOutcrop.Length && roll0 < 0.24f)
                        {
                            float sSc = math.lerp(0.76f, 1.34f, roll1);
                            float dipYaw = 32.0f + (roll0 - 0.12f) * 60.0f;
                            OutShaleOutcrop[cShale++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.36f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(dipYaw))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sSc, sSc * math.lerp(0.78f, 1.12f, roll0)),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sSc, 0, TerrainPropPackV6.KindFlagHero),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.ShatteredCity, 1, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(37, 0, TerrainPropPackV6.KindFlagHero),
                            };
                        }
                        else if (roll0 > 0.80f && cShrubDry < OutShrubDry.Length)
                        {
                            float sdSc = math.lerp(0.62f, 1.04f, roll1);
                            OutShrubDry[cShrubDry++] = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.05f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sdSc, sdSc * 0.82f),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sdSc, 0, TerrainPropPackV6.KindFlagScatter),
                                VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.ShatteredCity, 7, wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(7, 0, TerrainPropPackV6.KindFlagScatter),
                            };
                        }
                        continue;
                    }

                    // ── F. 03 澄净领地（盐化惨白枯木残桩与倒木） & Biome 6（荒原外延带）：严格 0 绿树/花树/绿灌木 ──
                    bool isWasteland = biome == BiomeIdV6.WastelandFringe;
                    bool isSediment = biome == BiomeIdV6.SedimentLake;
                    if (!isWasteland && !isSediment) continue;

                    float snagProb = isWasteland ? 0.14f : 0.16f;
                    float stumpProb = isWasteland ? 0.10f : 0.12f;
                    float logProb = isSediment ? 0.08f : 0.0f;
                    float shrubDryProb = isWasteland ? 0.30f : 0.12f;
                    float screeProb = isWasteland ? 0.34f : 0.18f;
                    bool clearForDryWood = clearForTree && (!isWasteland || hC >= WaterY + 1.80f);

                    if (clearForDryWood && slopeDeg < 26.0f && roll0 < snagProb && cSnag < OutDeadSnag.Length)
                    {
                        float dSc = math.lerp(0.76f, 1.24f, roll1);
                        OutDeadSnag[cSnag++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.14f, OriginOffset.z + wz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(dSc, dSc * math.lerp(0.90f, 1.15f, roll0)),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(dSc, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(biome, 4, wear, 255),
                            AuxMeta = TerrainPropPackV6.PackAux(4, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }
                    else if (clearForDryWood && slopeDeg < 28.0f && roll0 >= snagProb && roll0 < snagProb + stumpProb && cStump < OutStump.Length)
                    {
                        float sSc = math.lerp(0.74f, 1.18f, roll1);
                        OutStump[cStump++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.12f, OriginOffset.z + wz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sSc, sSc * 0.92f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sSc, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(biome, 4, wear, 255),
                            AuxMeta = TerrainPropPackV6.PackAux(4, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }
                    else if (isSediment && clearForDryWood && roll0 >= snagProb + stumpProb && roll0 < snagProb + stumpProb + logProb && cLog < OutNurseLog.Length)
                    {
                        float lSc = math.lerp(0.72f, 1.12f, roll1);
                        OutNurseLog[cLog++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.06f, OriginOffset.z + wz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(lSc, lSc * 0.92f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(lSc, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(biome, 4, wear, 255),
                            AuxMeta = TerrainPropPackV6.PackAux(4, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }
                    else if (roll0 >= 0.40f && roll0 < 0.40f + shrubDryProb && cShrubDry < OutShrubDry.Length)
                    {
                        float sdSc = math.lerp(0.68f, 1.22f, roll1);
                        OutShrubDry[cShrubDry++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.05f, OriginOffset.z + wz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sdSc, sdSc * 0.94f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sdSc, 0, TerrainPropPackV6.KindFlagScatter),
                            VisualPack = TerrainPropPackV6.PackVisual(biome, 7, wear, 255),
                            AuxMeta = TerrainPropPackV6.PackAux(7, 0, TerrainPropPackV6.KindFlagScatter),
                        };
                    }
                    else if (roll0 >= 0.72f && roll0 < math.min(1.0f, 0.72f + screeProb))
                    {
                        float rSc = math.lerp(0.76f, 1.38f, roll1);
                        var rInst = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.06f, OriginOffset.z + wz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(rSc, rSc * 0.88f),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(rSc, 0, TerrainPropPackV6.KindFlagHero),
                            VisualPack = TerrainPropPackV6.PackVisual(biome, (byte)(h & 1u), wear, 255),
                            AuxMeta = TerrainPropPackV6.PackAux((ushort)(h & 1u), 0, TerrainPropPackV6.KindFlagHero),
                        };
                        if ((h & 1u) == 0u) { if (cScreeA < OutScreeA.Length) OutScreeA[cScreeA++] = rInst; }
                        else { if (cScreeB < OutScreeB.Length) OutScreeB[cScreeB++] = rInst; }
                    }
                }
            }
        }
    }
}
