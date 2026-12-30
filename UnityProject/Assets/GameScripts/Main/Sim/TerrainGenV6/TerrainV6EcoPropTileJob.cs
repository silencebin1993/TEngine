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
        public const int CapShrubPerTile = 48;
        public const int CapVinePerTile = 48;
        public const int CapCragPerTile = 4;
        public const int CountSlots = 25;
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
                default: return CragRidgeSpur;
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
                scratch.Counts);

            int slotCount = math.min(TerrainV6EcoPropConst.CountSlots, math.min(outSlots.Length, outCounts.Length));
            for (int s = 0; s < slotCount; s++)
            {
                TerrainPropInstance[] dst = outSlots[s];
                int len = math.min(scratch.Counts[s], dst.Length);
                outCounts[s] = len;
                if (len > 0)
                {
                    NativeArray<TerrainPropInstance>.Copy(scratch.GetSlot(s), 0, dst, 0, len);
                }
            }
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
        public NativeArray<int> OutCounts; // 0..3 Trees, 4..6 Deadwood, 7..10 Cutbank, 11..14 Scree/Cobble, 15..18 DiverseTrees, 19..21 Shrubs/Vines, 22..24 CragPeaks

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

                    // 伴生多态茂密灌木（沿树团外缘散落 1~2 丛 ShrubLush，variant=6）
                    int shrubTries = (t.AgeCohort == 0) ? 2 : 1;
                    for (int si = 0; si < shrubTries && cShrubLush < OutShrubLush.Length; si++)
                    {
                        uint sh = FastNoiseLite.HashUint(divHash, (uint)(si * 23 + 3), 0x53485242u, PlanetSeed);
                        if (((sh & 0xFFu) * (1.0f / 255.0f)) > 0.62f) continue;
                        float ang = ((sh >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                        float dist = math.lerp(2.4f, 5.8f, ((sh >> 16) & 0xFFu) * (1.0f / 255.0f));
                        math.sincos(ang, out float sa, out float ca);
                        float sx = t.PosXZ.x + ca * dist;
                        float sz = t.PosXZ.y + sa * dist;
                        if (sx < minWx || sx >= maxWx || sz < minWz || sz >= maxWz) continue;
                        float sH = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            sx, sz, out _, out float sRoad, out _, out float sPad, out byte sBiome, out _, out byte sOc, out _, out _, out _);
                        if (sOc != 0 || sRoad > 0.08f || sPad > 0.12f || sH < TerrainV6Const.DefaultWaterLevelY + 0.40f) continue;
                        float sc = math.lerp(0.68f, 1.24f, ((sh >> 20) & 0x0Fu) * (1.0f / 15.0f));
                        OutShrubLush[cShrubLush++] = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + sx, OriginOffset.y + sH - 0.06f, OriginOffset.z + sz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(ang)),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, sc * math.lerp(0.85f, 1.15f, ((sh >> 24) & 0x0Fu) * (1.0f / 15.0f))),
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

                // 在部分悬挑断层唇缘挂下悬垂藤蔓帘（variant=8，贴近崖壁朝河面自然垂落）
                if (cb.ModuleKind != (byte)EcoCutbankModuleKind.SlumpFan && cVine < OutVineHanging.Length && (cb.WearSeed & 3) == 1)
                {
                    float vSc = math.lerp(0.60f, 0.88f, (cb.WearSeed * (1.0f / 255.0f)));
                    float dropH = math.clamp(cb.ScaleY * 1.45f, 1.4f, 2.5f);
                    OutVineHanging[cVine++] = new TerrainPropInstance
                    {
                        PositionWS = new float3(
                            OriginOffset.x + cb.PositionWS.x + cb.OutwardToRiverXZ.x * 0.25f,
                            OriginOffset.y + cb.PositionWS.y - dropH,
                            OriginOffset.z + cb.PositionWS.z + cb.OutwardToRiverXZ.y * 0.25f),
                        RotQuatPacked = TerrainPropPackV6.PackSmallest3(q),
                        ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(vSc, vSc * 0.85f),
                        ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(vSc, 0, TerrainPropPackV6.KindFlagScatter),
                        VisualPack = TerrainPropPackV6.PackVisual(BiomeIdV6.TemperateValley, 8, cb.WearSeed, 255),
                        AuxMeta = TerrainPropPackV6.PackAux(8, 0, TerrainPropPackV6.KindFlagScatter),
                    };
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

                        // 旱地/坡肩稀疏枯枝灌木 ShrubDry（variant=7）
                        if (cShrubDry < OutShrubDry.Length && bareMask > 0.28f && (((h >> 22) & 0xFFu) * (1.0f / 255.0f)) < 0.24f)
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
                    else if (cShrubLush < OutShrubLush.Length && handM >= 0.42f && handM <= 2.40f && slopeDeg < 22.0f && (((h >> 18) & 0xFFu) * (1.0f / 255.0f)) < 0.14f)
                    {
                        // 河谷低湿地与温和坡脚点缀野生茂密灌木 ShrubLush（variant=6）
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

            // ── 4. 活跃场景内硬朗棱角岩雪山峰套件嵌入（64m 超瓦片内 4×4 粗扫锁定真正局部最高峰，严避核心/河道/道路/遗迹） ──
            if ((TileX & 1) == 0 && (TileZ & 1) == 0)
            {
                var cragZones = new NativeList<int>(32, Allocator.Temp);
                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Zones, in BucketRanges, in BucketZoneIndices,
                    (int)math.floor(minWx - 10f), (int)math.floor(minWz - 10f),
                    (int)math.ceil(minWx + TileSize * 2f + 10f), (int)math.ceil(minWz + TileSize * 2f + 10f),
                    ref cragZones);
                NativeArray<int> cragZonesArr = cragZones.AsArray();

                float bestH = -1e6f;
                float bestX = 0f, bestZ = 0f;
                byte bestBiome = BiomeIdV6.TemperateValley;
                bool foundPeak = false;
                for (int sz = 0; sz < 4; sz++)
                {
                    for (int sx = 0; sx < 4; sx++)
                    {
                        float px = minWx + (sx + 0.5f) * (TileSize * 0.5f);
                        float pz = minWz + (sz + 0.5f) * (TileSize * 0.5f);
                        float pdx = px - Planet.CoreX;
                        float pdz = pz - Planet.CoreY;
                        if (pdx * pdx + pdz * pdz < 78.0f * 78.0f) continue;

                        float ph = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides,
                            px, pz, out _, out float pRoad, out _, out float pPad, out byte pBiome, out _, out byte pOc, out _, out _, out _);
                        if (pOc != 0 || pRoad > 0.04f || pPad > 0.04f || ph < 12.8f) continue;
                        if (ph > bestH)
                        {
                            bestH = ph;
                            bestX = px;
                            bestZ = pz;
                            bestBiome = pBiome;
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
                        if (cRoadDist > cRoadHW + 22.0f && cRiverProx < 0.10f)
                        {
                            uint ch = FastNoiseLite.HashUint(unchecked((uint)TileX), unchecked((uint)TileZ), 0x43524147u, PlanetSeed);
                            float cYaw = ((ch >> 16) & 0xFFu) * (6.2831853f / 256.0f);
                            float cRoll = ((ch >> 24) & 0xFFu) * (1.0f / 255.0f);
                            byte cWear = (byte)((ch >> 12) & 0xFFu);

                            // 采样四周 r=12m 4 向最低地形高程 minRimH，确保 360° 全周深岩裙插进山坡 0 悬空黑边！
                            float hE = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, bestX + 12.0f, bestZ, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                            float hW = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, bestX - 12.0f, bestZ, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                            float hN = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, bestX, bestZ + 12.0f, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                            float hS = TerrainV6ContinuousField.EvaluatePointCore(in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in cragZonesArr, in RuntimeOverrides, bestX, bestZ - 12.0f, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                            float minRimH = math.min(math.min(hE, hW), math.min(hN, hS));

                            if (cNrmH >= 15.5f)
                            {
                                float sc = math.lerp(0.88f, 1.18f, ((ch >> 20) & 0x0Fu) * (1.0f / 15.0f));
                                float scY = sc * math.lerp(0.72f, 0.92f, cRoll);
                                float baseY = math.min(cNrmH - 3.5f * scY, minRimH + 13.5f * scY);
                                var cInst = new TerrainPropInstance
                                {
                                    PositionWS = new float3(OriginOffset.x + bestX, OriginOffset.y + baseY, OriginOffset.z + bestZ),
                                    RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(cYaw)),
                                    ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, scY),
                                    ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagHero),
                                    VisualPack = TerrainPropPackV6.PackVisual(cBiome, 10, cWear, 255),
                                    AuxMeta = TerrainPropPackV6.PackAux(10, 0, TerrainPropPackV6.KindFlagHero),
                                };
                                if (cRoll < 0.50f) { if (cCragA < OutCragPeakA.Length) OutCragPeakA[cCragA++] = cInst; }
                                else { if (cCragB < OutCragPeakB.Length) OutCragPeakB[cCragB++] = cInst; }
                            }
                            else if (cSlopeDeg >= 22.0f)
                            {
                                float sc = math.lerp(0.78f, 1.10f, ((ch >> 20) & 0x0Fu) * (1.0f / 15.0f));
                                float scY = sc * math.lerp(0.68f, 0.88f, cRoll);
                                float baseY = math.min(cNrmH - 3.0f * scY, minRimH + 10.0f * scY);
                                if (cCragSpur < OutCragRidgeSpur.Length)
                                {
                                    OutCragRidgeSpur[cCragSpur++] = new TerrainPropInstance
                                    {
                                        PositionWS = new float3(OriginOffset.x + bestX, OriginOffset.y + baseY, OriginOffset.z + bestZ),
                                        RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(cYaw)),
                                        ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, scY),
                                        ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagHero),
                                        VisualPack = TerrainPropPackV6.PackVisual(bestBiome, 10, cWear, 255),
                                        AuxMeta = TerrainPropPackV6.PackAux(10, 0, TerrainPropPackV6.KindFlagHero),
                                    };
                                }
                            }
                        }
                    }
                }
                cragZones.Dispose();
            }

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

            localZones.Dispose();
        }
    }
}
