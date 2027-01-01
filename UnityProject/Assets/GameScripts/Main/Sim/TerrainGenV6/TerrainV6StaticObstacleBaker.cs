using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// 轻量 blittable 地标碰撞圆模板（由 HotFix 将 PlanetArtPack.Landmarks.Entries 一次性转换后可选注入，
    /// 保持 AOT 层零 Unity Asset / ScriptableObject 依赖）。
    /// </summary>
    public struct TerrainV6LandmarkCircleTemplate
    {
        public int VariantIndex;
        public float LocalX;
        public float LocalZ;
        public float Radius;
    }

    /// <summary>
    /// 单个 32×32 Chunk 的确定性静态障碍烘焙结果（与相机视锥/缩放/LOD 完全解耦）。
    /// - ObstacleMask[1024]: 0=无阻挡，1=自然大石/树干，2=人造废墟/桥墩/线性工事；
    /// - Circles: 精确连续碰撞圆 float3(worldX, worldZ, radius)，供 CombatData.TerrainCircles 圆弧推挤。
    /// </summary>
    public sealed class TerrainV6StaticChunkObstacles
    {
        public readonly byte[] ObstacleMask = new byte[TerrainV6Const.ChunkCells];
        public float3[] Circles = Array.Empty<float3>();
        public int CircleCount => Circles != null ? Circles.Length : 0;
    }

    /// <summary>
    /// GenV6 单源确定性静态障碍烘焙器（AOT + Burst，零 GC 复用暂存区）：
    /// 直接复用既有渲染放置 Job（<see cref="JobEmitCliffTrimsV6"/>、<see cref="JobEmitDecalsAndScatterV6"/>、
    /// <see cref="TerrainV6EcoPropRunner.RunTile"/>）与 <see cref="TerrainV6MacroPlan.Landmarks"/>，
    /// 确保寻路格网与连续物理碰撞圆与实际渲染 100% 严格对齐，零复制漂移。
    /// </summary>
    public sealed class TerrainV6StaticObstacleBaker : IDisposable
    {
        public const float MinObstacleRadius = 0.65f;
        public const float MinTrunkRadius = 0.24f;
        public const float CoreClearanceRadius = 14.0f;
        public const float LandmarkSearchMarginM = 14.0f;
        public const int MaxCirclesPerChunk = 128;

        public const byte MaskNone = 0;
        public const byte MaskNatural = 1;
        public const byte MaskArtificial = 2;

        // 复用原生缓冲区，杜绝逐 Chunk Allocator.Persistent 反复分配
        private NativeArray<byte> _terrain36;
        private NativeArray<byte> _hazard32;
        private NativeArray<ChunkSemanticCell> _semantic36;
        private NativeList<TerrainPropInstance> _trims;
        private NativeList<TerrainPropInstance> _decals;
        private NativeList<TerrainPropInstance> _scatter;
        private NativeList<TerrainPropInstance> _grass;
        private NativeList<TerrainPropInstance> _linear;
        private NativeList<TerrainPropInstance> _banks;
        private NativeList<TerrainPropInstance> _riverBoulders;
        private TerrainV6EcoPropScratch _ecoScratch;

        // 中间候选圆（x=wx, y=wz, z=radius, w=maskKind）
        private NativeList<float4> _rawCandidates;
        private NativeList<float3> _filteredCircles;
        private NativeArray<byte> _maskOut;
        private NativeList<TerrainV6LandmarkCircleTemplate> _landmarkTemplates;
        private bool _hasLandmarkTemplates;
        private bool _disposed;

        public TerrainV6StaticObstacleBaker()
        {
            _terrain36 = new NativeArray<byte>(TerrainV6Const.MeshHaloCells, Allocator.Persistent);
            _hazard32 = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent);
            _semantic36 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.MeshHaloCells, Allocator.Persistent);
            _trims = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
            _decals = new NativeList<TerrainPropInstance>(96, Allocator.Persistent);
            _scatter = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
            _grass = new NativeList<TerrainPropInstance>(580, Allocator.Persistent);
            _linear = new NativeList<TerrainPropInstance>(64, Allocator.Persistent);
            _banks = new NativeList<TerrainPropInstance>(32, Allocator.Persistent);
            _riverBoulders = new NativeList<TerrainPropInstance>(64, Allocator.Persistent);
            _ecoScratch = new TerrainV6EcoPropScratch();
            _rawCandidates = new NativeList<float4>(192, Allocator.Persistent);
            _filteredCircles = new NativeList<float3>(MaxCirclesPerChunk, Allocator.Persistent);
            _maskOut = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent);
            _landmarkTemplates = new NativeList<TerrainV6LandmarkCircleTemplate>(32, Allocator.Persistent);
        }

        /// <summary>可选注入与 PlanetArtPack.Landmarks.Entries 同步的 blittable 废墟印章局部碰撞圆模板。</summary>
        public void SetLandmarkTemplates(IReadOnlyList<TerrainV6LandmarkCircleTemplate> templates)
        {
            if (_disposed) return;
            _landmarkTemplates.Clear();
            _hasLandmarkTemplates = false;
            if (templates == null || templates.Count == 0) return;
            for (int i = 0; i < templates.Count; i++)
            {
                if (templates[i].Radius > 0.01f)
                {
                    _landmarkTemplates.Add(templates[i]);
                }
            }
            _hasLandmarkTemplates = _landmarkTemplates.Length > 0;
        }

        /// <summary>
        /// 为指定 Chunk 烘焙确定性障碍掩码与精确连续碰撞圆（直接复用传入的 32×32 地形与语义缓冲，避免重复生成）。
        /// </summary>
        public void BakeChunk(
            TerrainV6MacroPlan plan,
            int chunkX,
            int chunkY,
            byte[] terrain32,
            byte[] hazard32,
            ChunkSemanticCell[] semantic32,
            TerrainV6StaticChunkObstacles dst)
        {
            if (_disposed || plan == null || !plan.IsCreated || dst == null) return;
            if (terrain32 == null || semantic32 == null ||
                terrain32.Length < TerrainV6Const.ChunkCells ||
                semantic32.Length < TerrainV6Const.ChunkCells)
            {
                return;
            }

            FillHalo36From32Clamped(terrain32, semantic32, _terrain36, _semantic36);
            if (hazard32 != null && hazard32.Length >= TerrainV6Const.ChunkCells)
            {
                NativeArray<byte>.Copy(hazard32, _hazard32, TerrainV6Const.ChunkCells);
            }
            else
            {
                for (int i = 0; i < TerrainV6Const.ChunkCells; i++) _hazard32[i] = 0;
            }

            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            NativeArray<BiomeOverrideZone> overrides = plan.RuntimeBiomeOverrides.AsArray();

            // 1) 草原母岩 (2.65~4.70m) + 非草原陡坡/岸边岩柱与大石（直接运行真实渲染 Job）
            var trimJob = new JobEmitCliffTrimsV6
            {
                PlanetSeed = plan.PlanetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = TerrainV6LodLevel.Lod0_Full32,
                ChunkSliceIndex = 0,
                TierStepMeters = TerrainV6Const.DefaultTierStepMeters,
                OriginOffset = float3.zero,
                UseContinuousField = 1,
                Planet = plan.Planet,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                RuntimeOverrides = overrides,
                TerrainCode36 = _terrain36,
                Semantic36 = _semantic36,
                OutTrims = _trims,
            };
            trimJob.Run();

            // 2) 草原母岩子岩 (OutRiverBoulders) + 线性工事 (OutLinear) + 散落乔木 (OutScatter)（直接运行真实渲染 Job）
            var scatterJob = new JobEmitDecalsAndScatterV6
            {
                PlanetSeed = plan.PlanetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = TerrainV6LodLevel.Lod0_Full32,
                ChunkSliceIndex = 0,
                TierStepMeters = TerrainV6Const.DefaultTierStepMeters,
                OriginOffset = float3.zero,
                UseContinuousField = 1,
                Planet = plan.Planet,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                RuntimeOverrides = overrides,
                TerrainCode36 = _terrain36,
                Hazard32 = _hazard32,
                Semantic36 = _semantic36,
                SkipVisualOnly = 1,
                OutDecals = _decals,
                OutScatter = _scatter,
                OutGrass = _grass,
                OutLinear = _linear,
                OutBanks = _banks,
                OutRiverBoulders = _riverBoulders,
            };
            scatterJob.Run();

            // 3) 生态瓦片（32×32m 与 Chunk 一一对应）：实体树干/枯木/河岸断层/故事墙栅栏/10类巨构/复合山岩
            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            TerrainV6EcoPropRunner.RunTile(
                plan,
                in eco,
                Vector3.zero,
                chunkX,
                chunkY,
                _ecoScratch.Oak,
                _ecoScratch.Birch,
                _ecoScratch.Willow,
                _ecoScratch.Pine,
                _ecoScratch.DeadSnag,
                _ecoScratch.NurseLog,
                _ecoScratch.Stump,
                _ecoScratch.CutbankStraight,
                _ecoScratch.CutbankCurveOut,
                _ecoScratch.CutbankEnd,
                _ecoScratch.CutbankSlumpFan,
                _ecoScratch.ScreeA,
                _ecoScratch.ScreeB,
                _ecoScratch.CobbleCoarse,
                _ecoScratch.CobbleFine,
                _ecoScratch.TreeUmbrella,
                _ecoScratch.TreeSlenderTall,
                _ecoScratch.TreeBlossom,
                _ecoScratch.TreeHalfDead,
                _ecoScratch.ShrubLush,
                _ecoScratch.ShrubDry,
                _ecoScratch.VineHanging,
                _ecoScratch.CragPeakA,
                _ecoScratch.CragPeakB,
                _ecoScratch.CragRidgeSpur,
                _ecoScratch.StoryWoodFence,
                _ecoScratch.StoryStoneWall,
                _ecoScratch.StorySignpost,
                _ecoScratch.StoryBridgeBollard,
                _ecoScratch.BasaltHexCluster,
                _ecoScratch.QuartzCrystalCluster,
                _ecoScratch.IceCliffWall,
                _ecoScratch.IcicleCascade,
                _ecoScratch.TiltedCommTower,
                _ecoScratch.BrokenViaductSpan,
                _ecoScratch.DesertMegapipeSpan,
                _ecoScratch.DesertSiloBase,
                _ecoScratch.ShaleOutcrop,
                _ecoScratch.SulfurVentCone,
                _ecoScratch.CragSteppedTerrace,
                _ecoScratch.CragTiltedSlab,
                _ecoScratch.CragTwinSpire,
                _ecoScratch.CragErodedPillar,
                _ecoScratch.CragFracturedButtress,
                _ecoScratch.Counts);

            // 4) 收集并过滤所有实体圆 + 栅格化到 32×32 ObstacleMask（纯值类型运算）
            _rawCandidates.Clear();
            float coreX = plan.Planet.CoreX;
            float coreZ = plan.Planet.CoreY;
            float minWx = chunkX * (float)TerrainV6Const.ChunkSize;
            float minWz = chunkY * (float)TerrainV6Const.ChunkSize;
            float maxWx = minWx + TerrainV6Const.ChunkSize;
            float maxWz = minWz + TerrainV6Const.ChunkSize;

            // 4a. Landmarks（优先保留：废墟城镇建筑 + 石拱桥/高架/龙门吊/巨管桥墩）
            CollectLandmarkCandidates(plan, minWx, minWz, maxWx, maxWz, coreX, coreZ);

            // 4b. 线性战地工事（OutLinear：路障/石墙/沙袋/残骸）
            for (int i = 0; i < _linear.Length; i++)
            {
                TerrainPropInstance inst = _linear[i];
                float sXZ = UnpackScaleXZ(in inst);
                ushort arch = (ushort)(inst.AuxMeta & 0xFFFFu);
                float baseR = arch == TerrainLinearArchetypeV6.BattleWreck ? 1.35f
                    : (arch == TerrainLinearArchetypeV6.RoadBarrier ? 1.15f
                    : (arch == TerrainLinearArchetypeV6.StoneWall ? 1.00f : 0.95f));
                float r = math.clamp(baseR * sXZ, 0.70f, 2.20f);
                TryAddCandidate(inst.PositionWS.x, inst.PositionWS.z, r, MaskArtificial, coreX, coreZ, terrain32, minWx, minWz, checkRoadCenter: true);
            }

            // 4c. 草原母岩与非草原岩柱/大石（OutTrims）
            for (int i = 0; i < _trims.Length; i++)
            {
                TerrainPropInstance inst = _trims[i];
                float sXZ = UnpackScaleXZ(in inst);
                ushort arch = (ushort)(inst.AuxMeta & 0xFFFFu);
                TerrainV6PrairieCluster.GetMotherRockBounds(arch, out float nomW, out _, out _);
                float r = math.clamp(0.45f * sXZ * nomW, 0.70f, 2.60f);
                if (r < MinObstacleRadius) continue;
                TryAddCandidate(inst.PositionWS.x, inst.PositionWS.z, r, MaskNatural, coreX, coreZ, terrain32, minWx, minWz, checkRoadCenter: true);
            }

            // 4d. 草原母岩周边子岩（OutRiverBoulders，>= 0.65m 才阻挡）
            for (int i = 0; i < _riverBoulders.Length; i++)
            {
                TerrainPropInstance inst = _riverBoulders[i];
                float sXZ = UnpackScaleXZ(in inst);
                float r = 0.45f * sXZ * TerrainV6PrairieCluster.RiverBoulderNominalWidth;
                if (r < MinObstacleRadius) continue;
                TryAddCandidate(inst.PositionWS.x, inst.PositionWS.z, math.min(r, 1.85f), MaskNatural, coreX, coreZ, terrain32, minWx, minWz, checkRoadCenter: true);
            }

            // 4e. 散落高大乔木（OutScatter 中的 JungleTree）：使用树干最小阈值 MinTrunkRadius，防止整片森林穿模
            for (int i = 0; i < _scatter.Length; i++)
            {
                TerrainPropInstance inst = _scatter[i];
                ushort arch = (ushort)(inst.AuxMeta & 0xFFFFu);
                if (arch != TerrainScatterArchetypeV6.JungleTree) continue;
                float sXZ = UnpackScaleXZ(in inst);
                float r = math.clamp(0.45f * sXZ, MinTrunkRadius, 1.25f);
                if (r < MinTrunkRadius) continue;
                TryAddCandidate(inst.PositionWS.x, inst.PositionWS.z, r, MaskNatural, coreX, coreZ, terrain32, minWx, minWz, checkRoadCenter: true);
            }

            // 4f. 生态道具瓦片（全部 44 槽，统一经 TerrainV6EcoPropConst.GetSolidRadiusForSlot；
            // 碎石/卵石/灌木/藤蔓已在 GetSolidRadiusForSlot 返回 0，其余实体树干/枯木/木栅栏/巨构/复合山岩按 MinTrunkRadius 保留防穿树！）
            for (int slot = 0; slot < TerrainV6EcoPropConst.CountSlots; slot++)
            {
                float baseR = TerrainV6EcoPropConst.GetSolidRadiusForSlot(slot, out float minR, out float maxR);
                if (baseR <= 0f) continue;
                int cnt = _ecoScratch.Counts[slot];
                if (cnt <= 0) continue;
                NativeArray<TerrainPropInstance> arr = _ecoScratch.GetSlot(slot);
                byte kind = (slot == 25 || slot == 26 || slot == 28 || slot == 33 || slot == 34 || slot == 35 || slot == 36)
                    ? MaskArtificial
                    : MaskNatural;
                for (int i = 0; i < cnt; i++)
                {
                    TerrainPropInstance inst = arr[i];
                    float sXZ = UnpackScaleXZ(in inst);
                    float r = math.clamp(baseR * sXZ, minR, maxR);
                    if (r < MinTrunkRadius) continue;
                    TryAddCandidate(inst.PositionWS.x, inst.PositionWS.z, r, kind, coreX, coreZ, terrain32, minWx, minWz, checkRoadCenter: true);
                }
            }

            // 5) 优先级去重 + 栅格化写入 _maskOut
            var finalizeJob = new JobFinalizeChunkObstaclesV6
            {
                RawCandidates = _rawCandidates.AsArray(),
                Terrain32 = _terrain36,
                ChunkX = chunkX,
                ChunkY = chunkY,
                CoreX = coreX,
                CoreZ = coreZ,
                MaxCircles = MaxCirclesPerChunk,
                OutCircles = _filteredCircles,
                OutMask = _maskOut,
            };
            finalizeJob.Run();

            NativeArray<byte>.Copy(_maskOut, dst.ObstacleMask, TerrainV6Const.ChunkCells);
            int finalCount = _filteredCircles.Length;
            if (finalCount == 0)
            {
                dst.Circles = Array.Empty<float3>();
            }
            else
            {
                if (dst.Circles == null || dst.Circles.Length != finalCount)
                {
                    dst.Circles = new float3[finalCount];
                }
                for (int i = 0; i < finalCount; i++)
                {
                    dst.Circles[i] = _filteredCircles[i];
                }
            }
        }

        private void CollectLandmarkCandidates(
            TerrainV6MacroPlan plan,
            float minWx,
            float minWz,
            float maxWx,
            float maxWz,
            float coreX,
            float coreZ)
        {
            if (!plan.Landmarks.IsCreated) return;
            float qMinX = minWx - LandmarkSearchMarginM;
            float qMinZ = minWz - LandmarkSearchMarginM;
            float qMaxX = maxWx + LandmarkSearchMarginM;
            float qMaxZ = maxWz + LandmarkSearchMarginM;

            for (int i = 0; i < plan.Landmarks.Length; i++)
            {
                PlannedLandmarkSlot lm = plan.Landmarks[i];
                float ox = lm.OriginX + 0.5f;
                float oz = lm.OriginY + 0.5f;
                if (ox < qMinX || ox > qMaxX || oz < qMinZ || oz > qMaxZ) continue;

                float yawDeg = math.abs(lm.YawDegrees) > 1e-4f ? lm.YawDegrees : (lm.Rotation90 & 3) * 90f;
                float rad = math.radians(yawDeg);
                math.sincos(rad, out float sin, out float cos);

                void AddLocal(float lx, float lz, float r)
                {
                    if (r < MinObstacleRadius) return;
                    float wx = ox + (lx * cos + lz * sin);
                    float wz = oz + (-lx * sin + lz * cos);
                    // 仅保留与本 Chunk（含外扩边距 2m）相交的圆，避免邻块圆污染远处格网
                    if (wx + r < minWx - 1f || wx - r > maxWx + 1f || wz + r < minWz - 1f || wz - r > maxWz + 1f) return;
                    float dxCore = wx - coreX;
                    float dzCore = wz - coreZ;
                    if (dxCore * dxCore + dzCore * dzCore < 12.0f * 12.0f) return;
                    _rawCandidates.Add(new float4(wx, wz, r, MaskArtificial));
                }

                switch (lm.Category)
                {
                    case LandmarkCategoryV6.StoneArchBridge:
                        AddLocal(-9.2f, 0f, 2.2f);
                        AddLocal(9.2f, 0f, 2.2f);
                        break;
                    case LandmarkCategoryV6.UrbanViaduct:
                        AddLocal(-6.2f, -2.5f, 1.05f);
                        AddLocal(-6.2f, 2.5f, 1.05f);
                        AddLocal(6.2f, -2.5f, 1.05f);
                        AddLocal(6.2f, 2.5f, 1.05f);
                        break;
                    case LandmarkCategoryV6.UrbanGantryCrane:
                        AddLocal(-5.5f, -3.5f, 0.9f);
                        AddLocal(-5.5f, 3.5f, 0.9f);
                        AddLocal(5.5f, -3.5f, 0.9f);
                        AddLocal(5.5f, 3.5f, 0.9f);
                        break;
                    case LandmarkCategoryV6.UrbanPipeBridge:
                        AddLocal(-6.8f, 0f, 0.9f);
                        AddLocal(6.8f, 0f, 0.9f);
                        break;
                    case LandmarkCategoryV6.RuinBlockLarge:
                    case LandmarkCategoryV6.RuinBlockMedium:
                    case LandmarkCategoryV6.RuinBlockSmall:
                    {
                        // 注意：RuinTownCenter 是开阔城镇广场锚点，TerrainV6WorldPresenter 不渲染其建筑，绝不得写入空气墙！
                        bool usedTemplate = false;
                        if (_hasLandmarkTemplates)
                        {
                            int variant = lm.ArchetypeVariant & 3;
                            for (int t = 0; t < _landmarkTemplates.Length; t++)
                            {
                                TerrainV6LandmarkCircleTemplate tpl = _landmarkTemplates[t];
                                if (tpl.VariantIndex != variant) continue;
                                AddLocal(tpl.LocalX, tpl.LocalZ, tpl.Radius);
                                usedTemplate = true;
                            }
                        }
                        if (!usedTemplate)
                        {
                            float w = math.max(2f, lm.FootprintW);
                            float h = math.max(2f, lm.FootprintH);
                            float shortSide = math.min(w, h);
                            float longSide = math.max(w, h);
                            float r = math.clamp(shortSide * 0.44f, 1.1f, 4.5f);
                            if (longSide > shortSide * 1.45f)
                            {
                                float off = math.max(0.5f, (longSide - shortSide) * 0.35f);
                                if (w >= h)
                                {
                                    AddLocal(-off, 0f, r);
                                    AddLocal(off, 0f, r);
                                }
                                else
                                {
                                    AddLocal(0f, -off, r);
                                    AddLocal(0f, off, r);
                                }
                            }
                            else
                            {
                                AddLocal(0f, 0f, r);
                            }
                        }
                        break;
                    }
                }
            }
        }

        private void TryAddCandidate(
            float wx,
            float wz,
            float r,
            byte maskKind,
            float coreX,
            float coreZ,
            byte[] terrain32,
            float minWx,
            float minWz,
            bool checkRoadCenter)
        {
            if (r < MinTrunkRadius) return;
            float dxCore = wx - coreX;
            float dzCore = wz - coreZ;
            if (dxCore * dxCore + dzCore * dzCore < CoreClearanceRadius * CoreClearanceRadius) return;

            if (checkRoadCenter)
            {
                int lx = (int)math.floor(wx - minWx);
                int lz = (int)math.floor(wz - minWz);
                if (lx >= 0 && lx < TerrainV6Const.ChunkSize && lz >= 0 && lz < TerrainV6Const.ChunkSize)
                {
                    if (terrain32[lz * TerrainV6Const.ChunkSize + lx] == TerrainCodeV6.Road)
                    {
                        return;
                    }
                }
            }
            _rawCandidates.Add(new float4(wx, wz, r, maskKind));
        }

        private static float UnpackScaleXZ(in TerrainPropInstance inst)
        {
            float sx = math.abs(math.f16tof32((ushort)(inst.ScaleXY_F16x2 & 0xFFFFu)));
            float sz = math.abs(math.f16tof32((ushort)(inst.ScaleZ_SliceFlags & 0xFFFFu)));
            return math.max(0.2f, (sx + sz) * 0.5f);
        }

        private static void FillHalo36From32Clamped(
            byte[] src32,
            ChunkSemanticCell[] sem32,
            NativeArray<byte> dstT36,
            NativeArray<ChunkSemanticCell> dstS36)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;
            const int Margin = TerrainV6Const.MeshHaloMargin;
            for (int hy = 0; hy < Halo; hy++)
            {
                int ly = math.clamp(hy - Margin, 0, CS - 1);
                int srcRow = ly * CS;
                int dstRow = hy * Halo;
                for (int hx = 0; hx < Halo; hx++)
                {
                    int lx = math.clamp(hx - Margin, 0, CS - 1);
                    dstT36[dstRow + hx] = src32[srcRow + lx];
                    dstS36[dstRow + hx] = sem32[srcRow + lx];
                }
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct JobFinalizeChunkObstaclesV6 : IJob
        {
            [ReadOnly] public NativeArray<float4> RawCandidates;
            [ReadOnly] public NativeArray<byte> Terrain32; // 36×36 halo (读取 Margin 偏移区)
            public int ChunkX;
            public int ChunkY;
            public float CoreX;
            public float CoreZ;
            public int MaxCircles;
            public NativeList<float3> OutCircles;
            public NativeArray<byte> OutMask;

            public void Execute()
            {
                OutCircles.Clear();
                const int CS = TerrainV6Const.ChunkSize;
                const int Halo = TerrainV6Const.MeshHaloSize;
                const int Margin = TerrainV6Const.MeshHaloMargin;

                for (int i = 0; i < CS * CS; i++) OutMask[i] = 0;

                int n = RawCandidates.Length;
                if (n == 0) return;

                // 1) 按“人造地标优先、其次半径从大到小”确定性排序（插入排序，典型 n <= 64）
                var sorted = new NativeList<float4>(n, Allocator.Temp);
                for (int i = 0; i < n; i++) sorted.Add(RawCandidates[i]);
                for (int i = 1; i < sorted.Length; i++)
                {
                    float4 key = sorted[i];
                    int j = i - 1;
                    while (j >= 0 && CompareHigherPriority(key, sorted[j]))
                    {
                        sorted[j + 1] = sorted[j];
                        j--;
                    }
                    sorted[j + 1] = key;
                }

                // 2) 去重：若某圆中心与已保留圆距 < 0.35m 或完全被更优先且更大的圆吞没，跳过
                for (int i = 0; i < sorted.Length && OutCircles.Length < MaxCircles; i++)
                {
                    float4 c = sorted[i];
                    bool dup = false;
                    for (int k = 0; k < OutCircles.Length; k++)
                    {
                        float3 kept = OutCircles[k];
                        float d = math.distance(new float2(c.x, c.y), new float2(kept.x, kept.y));
                        if (d < 0.35f || d + c.z <= kept.z + 0.10f)
                        {
                            dup = true;
                            break;
                        }
                    }
                    if (!dup)
                    {
                        OutCircles.Add(new float3(c.x, c.y, c.z));
                    }
                }

                // 3) 栅格化到 32×32 ObstacleMask（保护 Road 与 Core 净空带不被覆盖；保证每个有效圆至少写入最近格）
                int bx = ChunkX * CS;
                int by = ChunkY * CS;
                for (int i = 0; i < sorted.Length; i++)
                {
                    float4 c = sorted[i];
                    byte kind = (byte)math.clamp((int)math.round(c.w), 1, 2);
                    // 栅格覆盖半径至少 0.75m（覆盖半格对角线 0.707m），杜绝 r=0.65~0.75m 岩石落格中心之间漏写 0 格
                    float gr = math.max(0.75f, c.z);
                    float gr2 = gr * gr;
                    int wrote = 0;
                    int x0 = math.max(bx, (int)math.floor(c.x - gr));
                    int x1 = math.min(bx + CS - 1, (int)math.ceil(c.x + gr));
                    int z0 = math.max(by, (int)math.floor(c.y - gr));
                    int z1 = math.min(by + CS - 1, (int)math.ceil(c.y + gr));
                    for (int gz = z0; gz <= z1; gz++)
                    {
                        int lz = gz - by;
                        for (int gx = x0; gx <= x1; gx++)
                        {
                            float dx = (gx - c.x);
                            float dz = (gz - c.y);
                            if (dx * dx + dz * dz > gr2) continue;
                            float cdx = gx - CoreX;
                            float cdz = gz - CoreZ;
                            if (cdx * cdx + cdz * cdz < 12.0f * 12.0f) continue;
                            int lx = gx - bx;
                            if (Terrain32[(lz + Margin) * Halo + (lx + Margin)] == TerrainCodeV6.Road) continue;
                            int idx = lz * CS + lx;
                            if (kind > OutMask[idx]) OutMask[idx] = kind;
                            wrote++;
                        }
                    }
                    if (wrote == 0)
                    {
                        int ngx = (int)math.round(c.x);
                        int ngz = (int)math.round(c.y);
                        int nlx = ngx - bx;
                        int nlz = ngz - by;
                        if (nlx >= 0 && nlx < CS && nlz >= 0 && nlz < CS)
                        {
                            float cdx = ngx - CoreX;
                            float cdz = ngz - CoreZ;
                            if (cdx * cdx + cdz * cdz >= 12.0f * 12.0f &&
                                Terrain32[(nlz + Margin) * Halo + (nlx + Margin)] != TerrainCodeV6.Road)
                            {
                                int idx = nlz * CS + nlx;
                                if (kind > OutMask[idx]) OutMask[idx] = kind;
                            }
                        }
                    }
                }

                sorted.Dispose();
            }

            private static bool CompareHigherPriority(float4 a, float4 b)
            {
                if (a.w != b.w) return a.w > b.w; // Artificial(2) 优先于 Natural(1)
                if (math.abs(a.z - b.z) > 1e-4f) return a.z > b.z;
                if (math.abs(a.x - b.x) > 1e-4f) return a.x < b.x;
                return a.y < b.y;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_terrain36.IsCreated) _terrain36.Dispose();
            if (_hazard32.IsCreated) _hazard32.Dispose();
            if (_semantic36.IsCreated) _semantic36.Dispose();
            if (_trims.IsCreated) _trims.Dispose();
            if (_decals.IsCreated) _decals.Dispose();
            if (_scatter.IsCreated) _scatter.Dispose();
            if (_grass.IsCreated) _grass.Dispose();
            if (_linear.IsCreated) _linear.Dispose();
            if (_banks.IsCreated) _banks.Dispose();
            if (_riverBoulders.IsCreated) _riverBoulders.Dispose();
            _ecoScratch?.Dispose();
            if (_rawCandidates.IsCreated) _rawCandidates.Dispose();
            if (_filteredCircles.IsCreated) _filteredCircles.Dispose();
            if (_maskOut.IsCreated) _maskOut.Dispose();
            if (_landmarkTemplates.IsCreated) _landmarkTemplates.Dispose();
        }
    }
}
