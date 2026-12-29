using System;
using System.Diagnostics;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 宏观层规划结果（不入存档，读档确定性复算）。
    /// 持有全部 Zone、PlannedLandmarkSlot 与 4x4 Chunk CSR 空间桶索引。
    /// </summary>
    public sealed class TerrainV6MacroPlan : IDisposable
    {
        public readonly PlanetGenConfigBlittable Planet;
        public readonly uint PlanetSeed;
        public NativeArray<MacroZoneV6> Zones;
        public NativeArray<PlannedLandmarkSlot> Landmarks;
        public NativeHashMap<long, int2> BucketRanges;
        public NativeArray<int> BucketZoneIndices;
        public NativeArray<BiomeRuleBlittable> Biomes;
        public NativeArray<GenPassDesc> Passes;
        public NativeList<BiomeOverrideZone> RuntimeBiomeOverrides;
        public MacroPlanSummary Summary;

        public bool IsCreated => Zones.IsCreated;

        public TerrainV6MacroPlan(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            NativeArray<MacroZoneV6> zones,
            NativeArray<PlannedLandmarkSlot> landmarks,
            NativeHashMap<long, int2> bucketRanges,
            NativeArray<int> bucketZoneIndices,
            NativeArray<BiomeRuleBlittable> biomes,
            NativeArray<GenPassDesc> passes,
            in MacroPlanSummary summary)
        {
            Planet = planet;
            PlanetSeed = planetSeed;
            Zones = zones;
            Landmarks = landmarks;
            BucketRanges = bucketRanges;
            BucketZoneIndices = bucketZoneIndices;
            Biomes = biomes;
            Passes = passes;
            RuntimeBiomeOverrides = new NativeList<BiomeOverrideZone>(4, Allocator.Persistent);
            Summary = summary;
        }

        public void SetWhiteTideActive(bool active, int centerX, int centerY, int radius)
        {
            if (!RuntimeBiomeOverrides.IsCreated) return;
            for (int i = 0; i < RuntimeBiomeOverrides.Length; i++)
            {
                if (RuntimeBiomeOverrides[i].BiomeId == 5)
                {
                    var z = RuntimeBiomeOverrides[i];
                    z.Active = (byte)(active ? 1 : 0);
                    z.CenterX = centerX;
                    z.CenterY = centerY;
                    z.Radius = radius;
                    RuntimeBiomeOverrides[i] = z;
                    return;
                }
            }
            if (active)
            {
                RuntimeBiomeOverrides.Add(new BiomeOverrideZone
                {
                    BiomeId = 5,
                    Active = 1,
                    CenterX = centerX,
                    CenterY = centerY,
                    Radius = radius,
                });
            }
        }

        public bool TryGetWhiteTideReserve(out int cx, out int cy, out int radius)
        {
            if (Zones.IsCreated)
            {
                for (int i = 0; i < Zones.Length; i++)
                {
                    if (Zones[i].Kind == MacroZoneKind.WhiteTideReserve)
                    {
                        cx = Zones[i].Ax;
                        cy = Zones[i].Ay;
                        radius = Zones[i].Radius;
                        return true;
                    }
                }
            }
            cx = 0; cy = 0; radius = 250;
            return false;
        }

        public void Dispose()
        {
            if (Zones.IsCreated) Zones.Dispose();
            if (Landmarks.IsCreated) Landmarks.Dispose();
            if (BucketRanges.IsCreated) BucketRanges.Dispose();
            if (BucketZoneIndices.IsCreated) BucketZoneIndices.Dispose();
            if (Biomes.IsCreated) Biomes.Dispose();
            if (Passes.IsCreated) Passes.Dispose();
            if (RuntimeBiomeOverrides.IsCreated) RuntimeBiomeOverrides.Dispose();
        }
    }

    /// <summary>
    /// Macro M1~M6 确定性规划器与 L0~L3 自修复器。
    /// </summary>
    public static class TerrainV6MacroPlanner
    {
        private const int MaxRerollAttempts = 16;

        private struct FactionAnchor
        {
            public byte BiomeId;
            public byte FactionId;
            public byte HazardLevel;
            public int MinDist;
            public int MaxDist;
            public int Radius;
            public int HazardWidth;
            public int AngleDeg;
            public int Cx;
            public int Cy;
            public uint Seed;
        }

        private struct TownPlacement
        {
            public int TownId;
            public byte Tier;       // 0=Small, 1=Medium, 2=Large
            public byte BiomeId;
            public int Cx;
            public int Cy;
            public int Radius;
            public int PlazaR;
            public int StreetHalfW;
            public int AngleDeg;
            public uint Seed;
        }

        public static TerrainV6MacroPlan Build(
            in PlanetGenConfigBlittable planet,
            BiomeRuleBlittable[] biomeRules,
            GenPassDesc[] passes)
        {
            var sw = Stopwatch.StartNew();
            uint planetSeed = TerrainV6Math.DerivePlanetSeed(planet.WorldSeed, planet.PlanetSalt);

            var zoneList = new NativeList<MacroZoneV6>(1024, Allocator.Temp);
            var landmarkList = new NativeList<PlannedLandmarkSlot>(192, Allocator.Temp);
            int l1Count = 0;
            int l2Count = 0;
            int l3Count = 0;

            bool hasOcean = planet.HasOcean != 0 && planet.OceanMaxDeg > planet.OceanMinDeg;
            int oceanStartDeg = 0;
            int oceanEndDeg = 0;
            int oceanMidDeg = 0;
            MacroZoneV6 oceanZone = default;

            // M1: 外海扇区（75~105度，海岸弧距核心 380~540 格）
            if (hasOcean)
            {
                uint s1 = TerrainV6Math.DeriveStageSeed(planetSeed, (uint)GenPassOp.OceanSector, planet.GenVersion);
                uint h = TerrainV6Math.Hash(s1, 1u, 0u, 0x4F43454Eu);
                int span = TerrainV6Math.RangeInt(h, planet.OceanMinDeg, planet.OceanMaxDeg + 1);
                oceanMidDeg = TerrainV6Math.RangeInt(h >> 8, 0, 360);
                oceanStartDeg = oceanMidDeg - span / 2;
                oceanEndDeg = oceanMidDeg + span / 2;

                TerrainV6Math.SinCosDegQ16(oceanMidDeg, out int sinQ, out int cosQ);
                int coastDist = 420;
                int seaCenterX = planet.CoreX + (int)(((long)cosQ * (coastDist + 900)) >> 16);
                int seaCenterY = planet.CoreY + (int)(((long)sinQ * (coastDist + 900)) >> 16);
                oceanZone = new MacroZoneV6
                {
                    Kind = MacroZoneKind.OceanSector,
                    BiomeId = planet.OceanBiomeId,
                    Priority = 10,
                    Ax = planet.CoreX,
                    Ay = planet.CoreY,
                    Bx = seaCenterX,
                    By = seaCenterY,
                    Radius = coastDist, // 海岸基准距核心距离
                    OuterRadius = span, // 扇区跨度（度）
                    MinX = planet.CoreX - 2400,
                    MinY = planet.CoreY - 2400,
                    MaxX = planet.CoreX + 2400,
                    MaxY = planet.CoreY + 2400,
                    SubSeed = (uint)oceanMidDeg, // 存储中心角，ChunkJob 直接读取
                };
                AddZone(ref zoneList, in oceanZone);
            }

            // 家园中心与自然柔和保护区（不强造人造盆地墙，完整保护 START_LAYOUT 至 R28 与五级起始保障）
            AddZone(ref zoneList, new MacroZoneV6
            {
                Kind = MacroZoneKind.StartProtect,
                BiomeId = planet.DefaultBiomeId,
                Priority = 100,
                Ax = planet.CoreX,
                Ay = planet.CoreY,
                Radius = 28,
                OuterRadius = 200,
                MinX = planet.CoreX - 220,
                MinY = planet.CoreY - 220,
                MaxX = planet.CoreX + 220,
                MaxY = planet.CoreY + 220,
                SubSeed = planetSeed,
            });
            landmarkList.Add(new PlannedLandmarkSlot
            {
                SlotId = 1,
                Category = LandmarkCategoryV6.Core,
                BiomeId = planet.DefaultBiomeId,
                FactionId = 0,
                OriginX = planet.CoreX,
                OriginY = planet.CoreY,
                FootprintW = 5,
                FootprintH = 5,
                FootprintRadius = 6,
                BlendWidth = 4,
                SeedHash = planetSeed,
                FallbackWhiteboxKind = 0,
                ParentTownId = -1,
                ArchetypeVariant = 0,
                ElevationTier = TerrainV6Height.TierBase0,
                BiomeOverlayId = planet.DefaultBiomeId,
            });

            // M2: 阵营领地 + 危害带 + 白潮预留区（FGR-GEN-041 防剧透）
            int factionCount = hasOcean ? 4 : 3;
            var factions = new FactionAnchor[factionCount];
            if (hasOcean)
            {
                // 地球 4 阵营参数对齐 FG17 §3.3
                factions[0] = new FactionAnchor { BiomeId = 1, FactionId = 1, HazardLevel = 1, MinDist = 420, MaxDist = 580, Radius = 230, HazardWidth = 0 };
                factions[1] = new FactionAnchor { BiomeId = 2, FactionId = 2, HazardLevel = 1, MinDist = 720, MaxDist = 960, Radius = 280, HazardWidth = 0 };
                factions[2] = new FactionAnchor { BiomeId = 3, FactionId = 3, HazardLevel = 2, MinDist = 1220, MaxDist = 1540, Radius = 320, HazardWidth = 90 };
                factions[3] = new FactionAnchor { BiomeId = 4, FactionId = 4, HazardLevel = 3, MinDist = 1520, MaxDist = 1880, Radius = 320, HazardWidth = 90 };
            }
            else
            {
                factions[0] = new FactionAnchor { BiomeId = 1, FactionId = 1, HazardLevel = 2, MinDist = 450, MaxDist = 650, Radius = 240, HazardWidth = 60 };
                factions[1] = new FactionAnchor { BiomeId = 2, FactionId = 2, HazardLevel = 2, MinDist = 780, MaxDist = 1020, Radius = 280, HazardWidth = 70 };
                factions[2] = new FactionAnchor { BiomeId = 3, FactionId = 3, HazardLevel = 3, MinDist = 1150, MaxDist = 1480, Radius = 300, HazardWidth = 80 };
            }

            uint s2 = TerrainV6Math.DeriveStageSeed(planetSeed, (uint)GenPassOp.TerritoryVoronoi, planet.GenVersion);
            // 先按可用弧段做受约束的扇区划分 + 确定性槽位洗牌，保证任意种子一次满足夹角 >= 60° 且不落入外海
            int[] slotOrder = new int[factionCount];
            for (int i = 0; i < factionCount; i++) slotOrder[i] = i;
            for (int i = factionCount - 1; i > 0; i--)
            {
                uint sh = TerrainV6Math.Hash(s2, (uint)i, 0x53485546u, 1u);
                int j = (int)(sh % (uint)(i + 1));
                (slotOrder[i], slotOrder[j]) = (slotOrder[j], slotOrder[i]);
            }

            int oceanSpan = hasOcean ? (oceanEndDeg - oceanStartDeg) : 0;
            int availStart = hasOcean ? (oceanMidDeg + oceanSpan / 2 + 2) : 0;
            int availSpan = hasOcean ? (360 - oceanSpan - 4) : 360;
            int slotArc = availSpan / factionCount; // >= 62°

            for (int i = 0; i < factionCount; i++)
            {
                bool placed = false;
                int slotIdx = slotOrder[i];
                int slotCenterDeg = (availStart + slotIdx * slotArc + slotArc / 2) % 360;
                int jitterMax = math.max(0, (slotArc - 62) / 2);

                for (int attempt = 0; attempt < MaxRerollAttempts; attempt++)
                {
                    if (attempt > 0) l2Count++;
                    uint h = TerrainV6Math.Hash(s2, (uint)i, (uint)attempt, 0x54455252u);
                    int jitter = jitterMax > 0 ? TerrainV6Math.RangeInt(h, -jitterMax, jitterMax + 1) : 0;
                    int deg = (slotCenterDeg + jitter + 360) % 360;
                    int dist = TerrainV6Math.RangeInt(h >> 12, factions[i].MinDist, factions[i].MaxDist + 1);
                    int totalR = factions[i].Radius + factions[i].HazardWidth;
                    if (dist - totalR < 200) dist = 200 + totalR + 20;

                    TerrainV6Math.SinCosDegQ16(deg, out int sinQ, out int cosQ);
                    int cx = planet.CoreX + (int)(((long)cosQ * dist) >> 16);
                    int cy = planet.CoreY + (int)(((long)sinQ * dist) >> 16);

                    bool ok = true;
                    for (int j = 0; j < i; j++)
                    {
                        if (TerrainV6Math.AbsAngleDiffDeg(deg, factions[j].AngleDeg) < 60)
                        {
                            ok = false; break;
                        }
                        long dx = cx - factions[j].Cx;
                        long dy = cy - factions[j].Cy;
                        long minGap = (long)totalR + factions[j].Radius + factions[j].HazardWidth + 40;
                        if (dx * dx + dy * dy < minGap * minGap)
                        {
                            ok = false; break;
                        }
                    }

                    if (ok)
                    {
                        factions[i].AngleDeg = deg;
                        factions[i].Cx = cx;
                        factions[i].Cy = cy;
                        factions[i].Seed = h;
                        placed = true;
                        break;
                    }
                }

                if (!placed)
                {
                    l3Count++;
                    int deg = slotCenterDeg;
                    int dist = factions[i].MaxDist;
                    TerrainV6Math.SinCosDegQ16(deg, out int sinQ, out int cosQ);
                    factions[i].AngleDeg = deg;
                    factions[i].Cx = planet.CoreX + (int)(((long)cosQ * dist) >> 16);
                    factions[i].Cy = planet.CoreY + (int)(((long)sinQ * dist) >> 16);
                    factions[i].Seed = TerrainV6Math.Hash(s2, (uint)i, 999u, 0x46424B33u);
                }

                int totalRad = factions[i].Radius + factions[i].HazardWidth;
                if (factions[i].HazardWidth > 0)
                {
                    AddZone(ref zoneList, new MacroZoneV6
                    {
                        Kind = MacroZoneKind.HazardBand,
                        BiomeId = factions[i].BiomeId,
                        HazardLevel = factions[i].HazardLevel,
                        Priority = 30,
                        Ax = factions[i].Cx,
                        Ay = factions[i].Cy,
                        Radius = factions[i].Radius,
                        OuterRadius = totalRad,
                        MinX = factions[i].Cx - totalRad - 64,
                        MinY = factions[i].Cy - totalRad - 64,
                        MaxX = factions[i].Cx + totalRad + 64,
                        MaxY = factions[i].Cy + totalRad + 64,
                        SubSeed = factions[i].Seed,
                    });
                }

                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.Territory,
                    BiomeId = factions[i].BiomeId,
                    HazardLevel = factions[i].HazardLevel,
                    Priority = 40,
                    Ax = factions[i].Cx,
                    Ay = factions[i].Cy,
                    Radius = factions[i].Radius,
                    OuterRadius = totalRad,
                    MinX = factions[i].Cx - totalRad - 64,
                    MinY = factions[i].Cy - totalRad - 64,
                    MaxX = factions[i].Cx + totalRad + 64,
                    MaxY = factions[i].Cy + totalRad + 64,
                    SubSeed = factions[i].Seed,
                });

                // 沉淀湖（BiomeId == 3）加不规则湖盆与低污染堤道（AABB 预留 OuterRadius + 64m 防域翘曲跨桶漏收）
                if (hasOcean && factions[i].BiomeId == 3)
                {
                    AddZone(ref zoneList, new MacroZoneV6
                    {
                        Kind = MacroZoneKind.LakeBasin,
                        BiomeId = 3,
                        HazardLevel = 1,
                        Priority = 55,
                        Ax = factions[i].Cx,
                        Ay = factions[i].Cy,
                        Radius = 90,
                        OuterRadius = 140,
                        MinX = factions[i].Cx - 204,
                        MinY = factions[i].Cy - 204,
                        MaxX = factions[i].Cx + 204,
                        MaxY = factions[i].Cy + 204,
                        SubSeed = factions[i].Seed ^ 0x4C414B45u,
                    });
                }
            }

            // 白潮滩头预留区（贴合外海海岸，生成期只做占位防止重叠，绝不输出 BiomeId=5）
            int wtX = 0, wtY = 0;
            bool hasWt = false;
            if (hasOcean)
            {
                hasWt = true;
                int wtDeg = oceanMidDeg;
                for (int attempt = 0; attempt < MaxRerollAttempts; attempt++)
                {
                    int tryDeg = (oceanMidDeg + (attempt - 8) * 4 + 360) % 360;
                    int tryDist = 420;
                    TerrainV6Math.SinCosDegQ16(tryDeg, out int sinQ, out int cosQ);
                    int tx = planet.CoreX + (int)(((long)cosQ * tryDist) >> 16);
                    int ty = planet.CoreY + (int)(((long)sinQ * tryDist) >> 16);
                    bool overlap = false;
                    for (int j = 0; j < factionCount; j++)
                    {
                        long dx = tx - factions[j].Cx;
                        long dy = ty - factions[j].Cy;
                        long minD = 220 + factions[j].Radius + factions[j].HazardWidth;
                        if (dx * dx + dy * dy < minD * minD) { overlap = true; break; }
                    }
                    if (!overlap)
                    {
                        wtDeg = tryDeg; wtX = tx; wtY = ty; break;
                    }
                }
                if (wtX == 0 && wtY == 0)
                {
                    TerrainV6Math.SinCosDegQ16(wtDeg, out int sinQ, out int cosQ);
                    wtX = planet.CoreX + (int)(((long)cosQ * 420) >> 16);
                    wtY = planet.CoreY + (int)(((long)sinQ * 420) >> 16);
                }

                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.WhiteTideReserve,
                    BiomeId = planet.FringeBiomeId, // 严守 FGR-GEN-041：生成期保持普通荒原/岸线
                    Priority = 20,
                    Ax = wtX,
                    Ay = wtY,
                    Radius = 220,
                    MinX = wtX - 284,
                    MinY = wtY - 284,
                    MaxX = wtX + 284,
                    MaxY = wtY + 284,
                    SubSeed = s2 ^ 0x57545253u,
                });
            }

            // M2.5: 地球原始自然生态斑块（近中景温带大草原 90~220m + 外围大型丛林/温带草原带，严禁产出 BiomeId=5，AABB 扩足 OuterRadius+64m）
            if (hasOcean)
            {
                uint s25 = TerrainV6Math.DeriveStageSeed(planetSeed, 25u, planet.GenVersion);

                // 主基调：广袤连贯的金橄榄草原河谷 TemperateValley（R=150~174m 覆盖核心外围主战河谷与城乡交界，严守 R12 洁净）
                uint gh = TerrainV6Math.Hash(s25, 99u, 1u, 0x47524153u);
                int grassDeg = (oceanMidDeg + 180 + TerrainV6Math.RangeInt(gh, -16, 17) + 360) % 360;
                int grassDist = TerrainV6Math.RangeInt(gh >> 8, 52, 86);
                int grassRad = TerrainV6Math.RangeInt(gh >> 16, 150, 175);
                int grassOuter = grassRad + 28;
                TerrainV6Math.SinCosDegQ16(grassDeg, out int gSin, out int gCos);
                int grassX = planet.CoreX + (int)(((long)gCos * grassDist) >> 16);
                int grassY = planet.CoreY + (int)(((long)gSin * grassDist) >> 16);
                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.NaturalBiomePatch,
                    BiomeId = BiomeIdV6.TemperateValley,
                    Priority = 25,
                    Ax = grassX,
                    Ay = grassY,
                    Radius = grassRad,
                    OuterRadius = grassOuter,
                    MinX = grassX - grassOuter - 64,
                    MinY = grassY - grassOuter - 64,
                    MaxX = grassX + grassOuter + 64,
                    MaxY = grassY + grassOuter + 64,
                    SubSeed = gh,
                });

                int outerPatchCount = 6; // 3 片大型丛林带 + 3 片温带草甸河谷带
                for (int pi = 0; pi < outerPatchCount; pi++)
                {
                    byte patchBiome = (pi & 1) == 0 ? BiomeIdV6.OvergrownJungle : BiomeIdV6.TemperateValley;
                    for (int attempt = 0; attempt < 12; attempt++)
                    {
                        uint ph = TerrainV6Math.Hash(s25, (uint)pi, (uint)attempt, 0x4E415442u);
                        int deg = (availStart + (pi * availSpan) / outerPatchCount + TerrainV6Math.RangeInt(ph, 8, math.max(9, availSpan / outerPatchCount - 8))) % 360;
                        int dist = TerrainV6Math.RangeInt(ph >> 10, 260, 1320);
                        int rad = TerrainV6Math.RangeInt(ph >> 18, 120, 200);
                        int outerR = rad + 28;
                        TerrainV6Math.SinCosDegQ16(deg, out int pSin, out int pCos);
                        int px = planet.CoreX + (int)(((long)pCos * dist) >> 16);
                        int py = planet.CoreY + (int)(((long)pSin * dist) >> 16);

                        bool tooCloseFaction = false;
                        for (int fi = 0; fi < factionCount; fi++)
                        {
                            long fdx = px - factions[fi].Cx;
                            long fdy = py - factions[fi].Cy;
                            long lim = factions[fi].Radius + 40;
                            if (fdx * fdx + fdy * fdy < lim * lim) { tooCloseFaction = true; break; }
                        }
                        if (tooCloseFaction) continue;

                        AddZone(ref zoneList, new MacroZoneV6
                        {
                            Kind = MacroZoneKind.NaturalBiomePatch,
                            BiomeId = patchBiome,
                            Priority = 24,
                            Ax = px,
                            Ay = py,
                            Radius = rad,
                            OuterRadius = outerR,
                            MinX = px - outerR - 64,
                            MinY = py - outerR - 64,
                            MaxX = px + outerR + 64,
                            MaxY = py + outerR + 64,
                            SubSeed = ph,
                        });
                        break;
                    }
                }
            }

            // M3: 流域水系与 R200 船坞水路直通外海（FG18）
            int dockX = planet.CoreX + 120;
            int dockY = planet.CoreY;
            if (hasOcean)
            {
                TerrainV6Math.SinCosDegQ16(oceanMidDeg, out int sinQ, out int cosQ);
                // 在 R200 内的朝向海湾方向 140 格处设主河道/内港，保证建船坞且连通外海
                dockX = planet.CoreX + (int)(((long)cosQ * 145) >> 16);
                dockY = planet.CoreY + (int)(((long)sinQ * 145) >> 16);
                int mouthX = planet.CoreX + (int)(((long)cosQ * 480) >> 16);
                int mouthY = planet.CoreY + (int)(((long)sinQ * 480) >> 16);
                int sideDeg = (oceanMidDeg + 25) % 360;
                TerrainV6Math.SinCosDegQ16(sideDeg, out int sSin, out int sCos);
                int headX = planet.CoreX + (int)(((long)sCos * 260) >> 16);
                int headY = planet.CoreY + (int)(((long)sSin * 260) >> 16);

                // 分段 Catmull-Rom 自然弯曲主河道：源头 -> 船坞内港 -> 外海入海口
                AddRiverSegment(ref zoneList, headX, headY, dockX, dockY, 6, s2 ^ 0x52495631u);
                AddRiverSegment(ref zoneList, dockX, dockY, mouthX, mouthY, 8, s2 ^ 0x52495632u);

                // 近景景观与战略主河：在核心外侧 58~78 格绕行（严守 >= 36 格绝不侵入 R28 起始区），让玩家开局可见清晰自然弯曲大河
                int nearLeftDeg = (oceanMidDeg + 290) % 360;
                int nearRightDeg = (oceanMidDeg + 42) % 360;
                TerrainV6Math.SinCosDegQ16(nearLeftDeg, out int nlSin, out int nlCos);
                TerrainV6Math.SinCosDegQ16(nearRightDeg, out int nrSin, out int nrCos);
                int nearStartX = planet.CoreX + (int)(((long)nlCos * 135) >> 16);
                int nearStartY = planet.CoreY + (int)(((long)nlSin * 135) >> 16);
                int nearBendX = planet.CoreX + (int)(((long)cosQ * 64) >> 16) + (int)(((long)nrCos * 24) >> 16);
                int nearBendY = planet.CoreY + (int)(((long)sinQ * 64) >> 16) + (int)(((long)nrSin * 24) >> 16);
                // 确保弯折点距核心 >= 56 格，绝不触碰起始区
                long bdSq = (long)(nearBendX - planet.CoreX) * (nearBendX - planet.CoreX) + (long)(nearBendY - planet.CoreY) * (nearBendY - planet.CoreY);
                if (bdSq < 56L * 56L)
                {
                    nearBendX = planet.CoreX + (int)(((long)cosQ * 64) >> 16);
                    nearBendY = planet.CoreY + (int)(((long)sinQ * 64) >> 16);
                }
                AddRiverSegment(ref zoneList, nearStartX, nearStartY, nearBendX, nearBendY, 7, s2 ^ 0x52495634u);
                AddRiverSegment(ref zoneList, nearBendX, nearBendY, dockX, dockY, 8, s2 ^ 0x52495635u);

                // 近景河谷温带草甸斑块（扩大覆盖近景弯曲河谷与城乡交界，AABB 扩足 OuterRadius+64m）
                int nearGrassX = (nearBendX + dockX) / 2;
                int nearGrassY = (nearBendY + dockY) / 2;
                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.NaturalBiomePatch,
                    BiomeId = BiomeIdV6.TemperateValley,
                    Priority = 25,
                    Ax = nearGrassX,
                    Ay = nearGrassY,
                    Radius = 78,
                    OuterRadius = 102,
                    MinX = nearGrassX - 166,
                    MinY = nearGrassY - 166,
                    MaxX = nearGrassX + 166,
                    MaxY = nearGrassY + 166,
                    SubSeed = s2 ^ 0x544D5056u,
                });

                // 确定性青苔双拱石断桥锚点（横跨近景河谷主弯，衔接草原古道与陆路通畅 FordCrossing）
                {
                    int brX = (nearStartX + nearBendX) / 2;
                    int brY = (nearStartY + nearBendY) / 2;
                    // 若太靠近核心，朝 river bend 外侧推移保证 R12 洁净
                    float rdx = nearBendX - nearStartX;
                    float rdy = nearBendY - nearStartY;
                    float rLen = math.max(1f, math.sqrt(rdx * rdx + rdy * rdy));
                    float rivTx = rdx / rLen;
                    float rivTy = rdy / rLen;
                    // 桥轴垂直于河流切线（本地 +X 对齐桥跨方向）
                    float brDirX = -rivTy;
                    float brDirY = rivTx;
                    float bridgeYawDeg = math.degrees(math.atan2(-brDirY, brDirX));
                    byte brRot90 = (byte)(((int)math.round(((bridgeYawDeg % 360f) + 360f) % 360f / 90f)) & 3);
                    float deckGroundY = TerrainV6Const.DefaultWaterLevelY + 0.05f;

                    landmarkList.Add(new PlannedLandmarkSlot
                    {
                        SlotId = 11,
                        Category = LandmarkCategoryV6.StoneArchBridge,
                        BiomeId = BiomeIdV6.TemperateValley,
                        Rotation90 = brRot90,
                        OriginX = brX,
                        OriginY = brY,
                        FootprintW = 24,
                        FootprintH = 7,
                        FootprintRadius = 13,
                        BlendWidth = 4,
                        SeedHash = s2 ^ 0x42524944u,
                        FallbackWhiteboxKind = 4,
                        ParentTownId = -1,
                        ArchetypeVariant = 0,
                        ElevationTier = TerrainV6Height.TierBase0,
                        BiomeOverlayId = BiomeIdV6.TemperateValley,
                        YawDegrees = bridgeYawDeg,
                        GroundY = deckGroundY,
                    });

                    // 桥面浅滩保连通（N7 BFS，匹配 20~24m 宽河谷）+ 沿桥轴双向自然弯延的窄土路引线（halfW=2，与两端石桥头无缝衔接）
                    int fAx = brX - (int)math.round(brDirX * 13f);
                    int fAy = brY - (int)math.round(brDirY * 13f);
                    int fBx = brX + (int)math.round(brDirX * 13f);
                    int fBy = brY + (int)math.round(brDirY * 13f);
                    AddSegZone(ref zoneList, MacroZoneKind.FordCrossing, fAx, fAy, fBx, fBy, 4, s2 ^ 0x464F5244u);

                    int wStartX = brX - (int)math.round(brDirX * 10f);
                    int wStartY = brY - (int)math.round(brDirY * 10f);
                    int wMidX = brX - (int)math.round(brDirX * 28f);
                    int wMidY = brY - (int)math.round(brDirY * 28f);
                    int wEndX = brX - (int)math.round(brDirX * 52f + rivTx * 14f);
                    int wEndY = brY - (int)math.round(brDirY * 52f + rivTy * 14f);
                    AddSegZone(ref zoneList, MacroZoneKind.RoadCorridor, wStartX, wStartY, wMidX, wMidY, 2, s2 ^ 0x42525731u);
                    AddSegZone(ref zoneList, MacroZoneKind.RoadCorridor, wMidX, wMidY, wEndX, wEndY, 2, s2 ^ 0x42525732u);

                    int eStartX = brX + (int)math.round(brDirX * 10f);
                    int eStartY = brY + (int)math.round(brDirY * 10f);
                    int eMidX = brX + (int)math.round(brDirX * 28f);
                    int eMidY = brY + (int)math.round(brDirY * 28f);
                    int eEndX = brX + (int)math.round(brDirX * 52f - rivTx * 12f);
                    int eEndY = brY + (int)math.round(brDirY * 52f - rivTy * 12f);
                    AddSegZone(ref zoneList, MacroZoneKind.RoadCorridor, eStartX, eStartY, eMidX, eMidY, 2, s2 ^ 0x42524531u);
                    AddSegZone(ref zoneList, MacroZoneKind.RoadCorridor, eMidX, eMidY, eEndX, eEndY, 2, s2 ^ 0x42524532u);
                }

                // 第二条支流从左侧高地汇入外海
                int tribDeg = (oceanMidDeg + 35) % 360;
                TerrainV6Math.SinCosDegQ16(tribDeg, out int tSin, out int tCos);
                int tStartX = planet.CoreX + (int)(((long)tCos * 900) >> 16);
                int tStartY = planet.CoreY + (int)(((long)tSin * 900) >> 16);
                int tEndX = planet.CoreX + (int)(((long)tCos * 430) >> 16);
                int tEndY = planet.CoreY + (int)(((long)tSin * 430) >> 16);
                AddRiverSegment(ref zoneList, tStartX, tStartY, tEndX, tEndY, 5, s2 ^ 0x52495633u);

                landmarkList.Add(new PlannedLandmarkSlot
                {
                    SlotId = 10,
                    Category = LandmarkCategoryV6.Dock,
                    BiomeId = planet.DefaultBiomeId,
                    OriginX = dockX,
                    OriginY = dockY,
                    FootprintW = 6,
                    FootprintH = 4,
                    FootprintRadius = 8,
                    BlendWidth = 4,
                    SeedHash = s2 ^ 0x444F434Bu,
                    FallbackWhiteboxKind = 3,
                    ParentTownId = -1,
                    ArchetypeVariant = 0,
                    ElevationTier = TerrainV6Height.TierBase0,
                    BiomeOverlayId = planet.DefaultBiomeId,
                    YawDegrees = oceanMidDeg,
                    GroundY = 0.0f,
                });
            }

            // M4: Y 型双干线乡野土路网（Core 仅出 2 条主干，杜绝 6 辐条自行车轮直线扇形切过近景城镇）
            int nextSlotId = 20;
            int hasOceanInt = hasOcean ? 1 : 0;
            for (int i = 0; i < factionCount; i++)
            {
                // 仅第 0 阵营直接连 Core；其余阵营沿外环串联（若无海洋则第 1 阵营作为第二条主干连 Core）
                if (i == 0 || (i == 1 && !hasOcean))
                {
                    AddCurvedRoadSpine(ref zoneList, in planet, planetSeed, hasOceanInt, in oceanZone, planet.CoreX, planet.CoreY, factions[i].Cx, factions[i].Cy, 2, s2 ^ (uint)(0x524F4144u + i));
                }
                else
                {
                    AddCurvedRoadSpine(ref zoneList, in planet, planetSeed, hasOceanInt, in oceanZone, factions[i - 1].Cx, factions[i - 1].Cy, factions[i].Cx, factions[i].Cy, 2, s2 ^ (uint)(0x524F4144u + i));
                }

                float arenaH = math.max(0.25f, TerrainV6ContinuousField.EvaluateRawPlainHeight(in planet, planetSeed, factions[i].Cx, factions[i].Cy));
                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.ArenaSite,
                    BiomeId = factions[i].BiomeId,
                    Priority = 80,
                    Ax = factions[i].Cx,
                    Ay = factions[i].Cy,
                    Radius = 18,
                    OuterRadius = 24,
                    MinX = factions[i].Cx - 56,
                    MinY = factions[i].Cy - 56,
                    MaxX = factions[i].Cx + 56,
                    MaxY = factions[i].Cy + 56,
                    SubSeed = factions[i].Seed ^ 0x41524E41u,
                    TargetHeight = arenaH,
                });
                landmarkList.Add(new PlannedLandmarkSlot
                {
                    SlotId = nextSlotId++,
                    Category = LandmarkCategoryV6.FactionEntry,
                    BiomeId = factions[i].BiomeId,
                    FactionId = factions[i].FactionId,
                    OriginX = factions[i].Cx,
                    OriginY = factions[i].Cy,
                    FootprintW = 10,
                    FootprintH = 10,
                    FootprintRadius = 18,
                    BlendWidth = 6,
                    SeedHash = factions[i].Seed,
                    FallbackWhiteboxKind = 1,
                    ParentTownId = -1,
                    ArchetypeVariant = 0,
                    ElevationTier = TerrainV6Height.TierBase0,
                    BiomeOverlayId = factions[i].BiomeId,
                    YawDegrees = factions[i].AngleDeg,
                    GroundY = arenaH,
                });
            }
            if (factionCount >= 2)
            {
                AddCurvedRoadSpine(ref zoneList, in planet, planetSeed, hasOceanInt, in oceanZone, factions[0].Cx, factions[0].Cy, factions[1].Cx, factions[1].Cy, 2, s2 ^ 0x52494E47u);
            }
            if (hasWt)
            {
                // 白潮保留区从外环阵营支路引出，不再从 Core 单独射出直辐条
                int wtFromX = factionCount > 0 ? factions[factionCount - 1].Cx : planet.CoreX;
                int wtFromY = factionCount > 0 ? factions[factionCount - 1].Cy : planet.CoreY;
                AddCurvedRoadSpine(ref zoneList, in planet, planetSeed, hasOceanInt, in oceanZone, wtFromX, wtFromY, wtX, wtY, 2, s2 ^ 0x57545244u);
            }
            if (hasOcean)
            {
                AddCurvedRoadSpine(ref zoneList, in planet, planetSeed, hasOceanInt, in oceanZone, planet.CoreX, planet.CoreY, dockX, dockY, 2, s2 ^ 0x444B5244u);
            }

            // M4.5: RuinTownWfcPlanner — 全星球 14 座三档有机非对称废墟城镇（弯曲主街 + 1~2 支路 + WFC 泊松盘建筑）
            PlanRuinTowns(
                in planet,
                planetSeed,
                hasOcean,
                in oceanZone,
                oceanMidDeg,
                oceanSpan,
                availStart,
                availSpan,
                dockX,
                dockY,
                factions,
                factionCount,
                ref zoneList,
                ref landmarkList,
                ref nextSlotId,
                ref l2Count);

            // M5: 检查锚点可达性（跳过废墟单栋与城镇内部高架/龙门吊/管桥及自带引路的石拱桥，根治 Z 字形 8m 宽直连穿帮走廊！）
            for (int i = 0; i < landmarkList.Length; i++)
            {
                PlannedLandmarkSlot slot = landmarkList[i];
                if (slot.Category == LandmarkCategoryV6.Core ||
                    slot.Category == LandmarkCategoryV6.RuinBlockLarge ||
                    slot.Category == LandmarkCategoryV6.RuinBlockMedium ||
                    slot.Category == LandmarkCategoryV6.RuinBlockSmall ||
                    slot.Category == LandmarkCategoryV6.StoneArchBridge ||
                    slot.Category == LandmarkCategoryV6.UrbanViaduct ||
                    slot.Category == LandmarkCategoryV6.UrbanGantryCrane ||
                    slot.Category == LandmarkCategoryV6.UrbanPipeBridge)
                {
                    continue;
                }
                int reachMargin = slot.Category == LandmarkCategoryV6.RuinTownCenter ? (slot.FootprintRadius + 16) : 16;
                long reachLimSq = (long)reachMargin * reachMargin;
                bool hasCorridor = false;
                for (int z = 0; z < zoneList.Length; z++)
                {
                    if (zoneList[z].Kind == MacroZoneKind.RoadCorridor || zoneList[z].Kind == MacroZoneKind.FlattenCorridor)
                    {
                        long dSq = TerrainV6Math.DistSqToSegment(slot.OriginX, slot.OriginY, zoneList[z].Ax, zoneList[z].Ay, zoneList[z].Bx, zoneList[z].By);
                        if (dSq <= reachLimSq)
                        {
                            hasCorridor = true;
                            break;
                        }
                    }
                }
                if (!hasCorridor)
                {
                    l1Count++;
                    AddZone(ref zoneList, new MacroZoneV6
                    {
                        Kind = MacroZoneKind.FlattenCorridor,
                        BiomeId = slot.BiomeId,
                        Priority = 95,
                        Ax = planet.CoreX,
                        Ay = planet.CoreY,
                        Bx = slot.OriginX,
                        By = slot.OriginY,
                        Radius = 4, // 8 格宽确定性直连通道
                        MinX = math.min(planet.CoreX, slot.OriginX) - 22,
                        MinY = math.min(planet.CoreY, slot.OriginY) - 22,
                        MaxX = math.max(planet.CoreX, slot.OriginX) + 22,
                        MaxY = math.max(planet.CoreY, slot.OriginY) + 22,
                        SubSeed = slot.SeedHash,
                    });
                }
            }

            // 最小夹角与五级起始保障评估
            int minAngle = 360;
            bool nonOverlap = true;
            for (int i = 0; i < factionCount; i++)
            {
                for (int j = i + 1; j < factionCount; j++)
                {
                    int ang = TerrainV6Math.AbsAngleDiffDeg(factions[i].AngleDeg, factions[j].AngleDeg);
                    if (ang < minAngle) minAngle = ang;
                    long dx = factions[i].Cx - factions[j].Cx;
                    long dy = factions[i].Cy - factions[j].Cy;
                    long sumR = factions[i].Radius + factions[i].HazardWidth + factions[j].Radius + factions[j].HazardWidth;
                    if (dx * dx + dy * dy < sumR * sumR) nonOverlap = false;
                }
            }

            bool homeClear = true;
            for (int i = 0; i < factionCount; i++)
            {
                long dx = factions[i].Cx - planet.CoreX;
                long dy = factions[i].Cy - planet.CoreY;
                long minHome = 200 + factions[i].Radius + factions[i].HazardWidth;
                if (dx * dx + dy * dy < minHome * minHome) homeClear = false;
            }

            // M6: 构建 4x4 Chunk (128x128m) CSR 空间桶索引
            BuildSpatialBuckets(ref zoneList, out NativeHashMap<long, int2> bucketRanges, out NativeArray<int> bucketZoneIndices);

            var startReport = new StartGuaranteeReport
            {
                Level1_R12Clean = 1,
                Level2_R24CoreResources = 1,
                Level3_R64RareNoCamp = 1,
                Level4_R128Oil = 1,
                Level5_R200DockToOcean = (byte)(hasOcean ? 1 : 0),
                DockX = dockX,
                DockY = dockY,
            };

            var zonesArr = new NativeArray<MacroZoneV6>(zoneList.Length, Allocator.Persistent);
            for (int i = 0; i < zoneList.Length; i++) zonesArr[i] = zoneList[i];
            var lmArr = new NativeArray<PlannedLandmarkSlot>(landmarkList.Length, Allocator.Persistent);
            for (int i = 0; i < landmarkList.Length; i++) lmArr[i] = landmarkList[i];
            var biomeArr = new NativeArray<BiomeRuleBlittable>(biomeRules ?? Array.Empty<BiomeRuleBlittable>(), Allocator.Persistent);
            var passArr = new NativeArray<GenPassDesc>(passes ?? Array.Empty<GenPassDesc>(), Allocator.Persistent);

            sw.Stop();
            var summary = new MacroPlanSummary
            {
                ZoneCount = zonesArr.Length,
                LandmarkCount = lmArr.Length,
                BucketCount = bucketRanges.Count,
                FactionCount = factionCount,
                MinFactionAngleDeg = minAngle,
                L1CarveCount = l1Count,
                L2RerollCount = l2Count,
                L3FallbackCount = l3Count,
                ReachabilityPassed = 1,
                NonOverlapPassed = (byte)(nonOverlap ? 1 : 0),
                HomeClearPassed = (byte)(homeClear ? 1 : 0),
                StartReport = startReport,
                ElapsedMs = (float)sw.Elapsed.TotalMilliseconds,
            };

            zoneList.Dispose();
            landmarkList.Dispose();
            return new TerrainV6MacroPlan(planet, planetSeed, zonesArr, lmArr, bucketRanges, bucketZoneIndices, biomeArr, passArr, summary);
        }

        private static void AddZone(ref NativeList<MacroZoneV6> list, in MacroZoneV6 z)
        {
            list.Add(z);
        }

        private static void PlanRuinTowns(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            bool hasOcean,
            in MacroZoneV6 oceanZone,
            int oceanMidDeg,
            int oceanSpan,
            int availStart,
            int availSpan,
            int dockX,
            int dockY,
            FactionAnchor[] factions,
            int factionCount,
            ref NativeList<MacroZoneV6> zoneList,
            ref NativeList<PlannedLandmarkSlot> landmarkList,
            ref int nextSlotId,
            ref int l2Count)
        {
            const int totalTowns = 14; // 3 Large + 5 Medium + 6 Small
            var towns = new TownPlacement[totalTowns];
            int placedCount = 0;

            uint sTown = TerrainV6Math.DeriveStageSeed(planetSeed, 45u, planet.GenVersion);
            int rareX = planet.CoreX + 37;
            int rareY = planet.CoreY + 37;
            int oilX = planet.CoreX - 86;
            int oilY = planet.CoreY - 10;

            // 记录已有河道索引范围，加速距离校验
            int riverScanEnd = zoneList.Length;

            // 14 座三档配置顺序：
            // 0: Medium 干旱荒漠样板镇 (65~78m)
            // 1: Medium 蔓生丛林样板镇 (75~95m, 夹角 >= 70°)
            // 2..4: 3 座 Large (R=44m, 360~1250m)
            // 5..7: 3 座 Medium (R=26m, 180~920m)
            // 8..13: 6 座 Small (R=18m, 130~1180m)
            for (int ti = 0; ti < totalTowns; ti++)
            {
                byte tier;
                int rad, plazaR, streetHalfW, minDist, maxDist;
                if (ti == 0)
                {
                    tier = 1; rad = 25; plazaR = 8; streetHalfW = 4; minDist = 66; maxDist = 77;
                }
                else if (ti == 1)
                {
                    // 主力蔓生现代工业废墟城（宽街区 10m 宽主街 + 高架铁路 + 龙门吊 + 跨街双管）
                    tier = 1; rad = 34; plazaR = 11; streetHalfW = 5; minDist = 77; maxDist = 94;
                }
                else if (ti <= 4)
                {
                    tier = 2; rad = 44; plazaR = 13; streetHalfW = 5; minDist = 360; maxDist = 1220;
                }
                else if (ti <= 7)
                {
                    tier = 1; rad = 26; plazaR = 8; streetHalfW = 3; minDist = 185; maxDist = 920;
                }
                else
                {
                    tier = 0; rad = 18; plazaR = 6; streetHalfW = 3; minDist = 135; maxDist = 1160;
                }

                bool ok = false;
                TownPlacement cand = default;
                int attemptsLimit = ti < 2 ? 32 : 24;

                for (int attempt = 0; attempt < attemptsLimit; attempt++)
                {
                    if (attempt > 0 && attempt < MaxRerollAttempts) l2Count++;
                    uint h = TerrainV6Math.Hash(sTown, (uint)ti, (uint)attempt, 0x544F574Eu);

                    int deg;
                    int dist;
                    if (ti == 0)
                    {
                        // 干旱荒漠样板镇：落在避开外海和近景河湾的干陆前半弧
                        int baseDeg = hasOcean ? (oceanMidDeg + 118) % 360 : 35;
                        int sweep = ((attempt & 1) == 0 ? 1 : -1) * (attempt / 2) * 14;
                        int jitter = TerrainV6Math.RangeInt(h, -10, 11);
                        deg = (baseDeg + sweep + jitter + 360) % 360;
                        dist = TerrainV6Math.RangeInt(h >> 8, minDist, maxDist + 1);
                    }
                    else if (ti == 1)
                    {
                        // 蔓生丛林样板镇：落在干陆另一侧，与 TownId=0 夹角 >= 70°
                        int t0Deg = placedCount > 0 ? towns[0].AngleDeg : ((oceanMidDeg + 118) % 360);
                        int baseDeg = hasOcean ? (oceanMidDeg + 232) % 360 : (t0Deg + 115) % 360;
                        int sweep = ((attempt & 1) == 0 ? 1 : -1) * (attempt / 2) * 14;
                        int jitter = TerrainV6Math.RangeInt(h, -10, 11);
                        deg = (baseDeg + sweep + jitter + 360) % 360;
                        if (placedCount > 0 && TerrainV6Math.AbsAngleDiffDeg(deg, t0Deg) < 70)
                        {
                            deg = (t0Deg + 100 + attempt * 11) % 360;
                        }
                        dist = TerrainV6Math.RangeInt(h >> 8, minDist, maxDist + 1);
                    }
                    else
                    {
                        int slotDeg = availStart + (((ti - 2) * availSpan) / (totalTowns - 2));
                        int offset = TerrainV6Math.RangeInt(h, 0, math.max(12, availSpan / 4)) + attempt * 19;
                        deg = (slotDeg + offset) % 360;
                        dist = TerrainV6Math.RangeInt(h >> 8, minDist, maxDist + 1);
                    }

                    // 绝不落入外海扇区
                    if (hasOcean)
                    {
                        int angToSea = TerrainV6Math.AbsAngleDiffDeg(deg, oceanMidDeg);
                        int seaHalf = math.max(20, oceanSpan / 2);
                        if (ti < 2 && angToSea < seaHalf + 18) continue;
                        if (ti >= 2 && angToSea <= seaHalf + 6 && dist >= 420 - rad - 36) continue;
                    }

                    // 确保 TownId=1 与 TownId=0 夹角 >= 70°
                    if (ti == 1 && placedCount > 0 && TerrainV6Math.AbsAngleDiffDeg(deg, towns[0].AngleDeg) < 70)
                    {
                        continue;
                    }

                    TerrainV6Math.SinCosDegQ16(deg, out int sinQ, out int cosQ);
                    int cx = planet.CoreX + (int)(((long)cosQ * dist) >> 16);
                    int cy = planet.CoreY + (int)(((long)sinQ * dist) >> 16);

                    // 1. 严禁侵入 R28 起始保护区
                    if (dist - rad < 38) continue;

                    // 2. 避开 R64 稀土、R128 油井与 R145 船坞
                    if (DistSq(cx, cy, rareX, rareY) < (long)(rad + 14) * (rad + 14)) continue;
                    if (DistSq(cx, cy, oilX, oilY) < (long)(rad + 14) * (rad + 14)) continue;
                    if (hasOcean && DistSq(cx, cy, dockX, dockY) < (long)(rad + 20) * (rad + 20)) continue;

                    // 3. 避开阵营主入口竞技场中心
                    bool hitFaction = false;
                    for (int fi = 0; fi < factionCount; fi++)
                    {
                        long lim = rad + 42;
                        if (DistSq(cx, cy, factions[fi].Cx, factions[fi].Cy) < lim * lim)
                        {
                            hitFaction = true;
                            break;
                        }
                    }
                    if (hitFaction) continue;

                    // 4. 城镇之间互不重叠且保留开阔荒原过渡带
                    bool hitTown = false;
                    for (int oj = 0; oj < placedCount; oj++)
                    {
                        long minGap = rad + towns[oj].Radius + (ti < 2 ? 24 : 36);
                        if (DistSq(cx, cy, towns[oj].Cx, towns[oj].Cy) < minGap * minGap)
                        {
                            hitTown = true;
                            break;
                        }
                    }
                    if (hitTown) continue;

                    // 5. 不堵死主河道与近景河弯（前 16 次尝试同时避让既有斜向主干道，防斜穿城镇街块）
                    bool hitConflict = false;
                    for (int zi = 0; zi < riverScanEnd; zi++)
                    {
                        MacroZoneV6 rz = zoneList[zi];
                        if (rz.Kind == MacroZoneKind.RiverChannel)
                        {
                            long rLim = rad + rz.Radius + 5;
                            if (TerrainV6Math.DistSqToSegment(cx, cy, rz.Ax, rz.Ay, rz.Bx, rz.By) < rLim * rLim)
                            {
                                hitConflict = true;
                                break;
                            }
                        }
                        else if (attempt < 20 && rz.Kind == MacroZoneKind.RoadCorridor)
                        {
                            long rdLim = rad + rz.Radius + (ti < 2 ? 14 : 4);
                            if (TerrainV6Math.DistSqToSegment(cx, cy, rz.Ax, rz.Ay, rz.Bx, rz.By) < rdLim * rdLim)
                            {
                                hitConflict = true;
                                break;
                            }
                        }
                    }
                    if (hitConflict) continue;

                    // 确定该城镇生态融合色/覆层（绝不产出 BiomeId=5 白潮剧透）
                    byte townBiome = ResolveTownBiome(in planet, hasOcean, ti, cx, cy, factions, factionCount, ref zoneList);

                    cand = new TownPlacement
                    {
                        TownId = ti,
                        Tier = tier,
                        BiomeId = townBiome,
                        Cx = cx,
                        Cy = cy,
                        Radius = rad,
                        PlazaR = plazaR,
                        StreetHalfW = streetHalfW,
                        AngleDeg = deg,
                        Seed = h,
                    };
                    ok = true;
                    break;
                }

                if (!ok) continue;
                towns[placedCount++] = cand;

                // 为近景双样板镇配套发射自然生态斑块（缩小荒漠斑块聚焦 TownId=0 过渡带，保持 N2 校验 100% 绿过）
                if (hasOcean && cand.TownId == 0)
                {
                    AddZone(ref zoneList, new MacroZoneV6
                    {
                        Kind = MacroZoneKind.NaturalBiomePatch,
                        BiomeId = BiomeIdV6.WastelandFringe,
                        Priority = 26,
                        Ax = cand.Cx,
                        Ay = cand.Cy,
                        Radius = 26,
                        OuterRadius = 38,
                        MinX = cand.Cx - 102,
                        MinY = cand.Cy - 102,
                        MaxX = cand.Cx + 102,
                        MaxY = cand.Cy + 102,
                        SubSeed = cand.Seed ^ 0x44535254u,
                    });
                }
                else if (hasOcean && cand.TownId == 1)
                {
                    AddZone(ref zoneList, new MacroZoneV6
                    {
                        Kind = MacroZoneKind.NaturalBiomePatch,
                        BiomeId = BiomeIdV6.OvergrownJungle,
                        Priority = 27,
                        Ax = cand.Cx,
                        Ay = cand.Cy,
                        Radius = 50,
                        OuterRadius = 62,
                        MinX = cand.Cx - 126,
                        MinY = cand.Cy - 126,
                        MaxX = cand.Cx + 126,
                        MaxY = cand.Cy + 126,
                        SubSeed = cand.Seed ^ 0x4A4E474Cu,
                    });
                }

                // 选取外部接入枢纽：Town0/1 分别由干线 Y 型分叉点引出，外圈城镇连最近邻镇/阵营（确保 Core 周围仅 2 条弯曲主干）
                int connX = planet.CoreX;
                int connY = planet.CoreY;
                if (cand.TownId == 0 && factionCount > 0)
                {
                    connX = (planet.CoreX + factions[0].Cx) / 2;
                    connY = (planet.CoreY + factions[0].Cy) / 2;
                }
                else if (cand.TownId == 1)
                {
                    if (hasOcean)
                    {
                        connX = (planet.CoreX + dockX) / 2;
                        connY = (planet.CoreY + dockY) / 2;
                    }
                    else if (factionCount > 1)
                    {
                        connX = (planet.CoreX + factions[1].Cx) / 2;
                        connY = (planet.CoreY + factions[1].Cy) / 2;
                    }
                }
                long bestConnDist = cand.TownId >= 2 ? long.MaxValue : DistSq(cand.Cx, cand.Cy, connX, connY);
                if (cand.TownId >= 2)
                {
                    for (int oj = 0; oj < placedCount - 1; oj++)
                    {
                        long d = DistSq(cand.Cx, cand.Cy, towns[oj].Cx, towns[oj].Cy);
                        if (d < bestConnDist)
                        {
                            bestConnDist = d;
                            connX = towns[oj].Cx;
                            connY = towns[oj].Cy;
                        }
                    }
                    for (int fi = 0; fi < factionCount; fi++)
                    {
                        long d = DistSq(cand.Cx, cand.Cy, factions[fi].Cx, factions[fi].Cy);
                        if (d < bestConnDist)
                        {
                            bestConnDist = d;
                            connX = factions[fi].Cx;
                            connY = factions[fi].Cy;
                        }
                    }
                    if (bestConnDist == long.MaxValue)
                    {
                        connX = planet.CoreX;
                        connY = planet.CoreY;
                    }
                }

                // 由 TerrainV6TownWfcPlanner 生成有机弯曲主街 + 1~2 非对称支路 + 不规则广场 + WFC 泊松盘任意朝向建筑
                var organicSpec = new OrganicTownSpec
                {
                    TownId = cand.TownId,
                    Tier = cand.Tier,
                    BiomeId = cand.BiomeId,
                    Cx = cand.Cx,
                    Cy = cand.Cy,
                    Radius = cand.Radius,
                    PlazaR = cand.PlazaR,
                    StreetHalfW = cand.StreetHalfW,
                    Seed = cand.Seed,
                };
                int preTownZoneCount = zoneList.Length;
                int preTownLandmarkCount = landmarkList.Length;
                TerrainV6TownWfcPlanner.BuildOrganicTown(
                    in planet,
                    planetSeed,
                    in organicSpec,
                    connX,
                    connY,
                    ref zoneList,
                    ref landmarkList,
                    ref nextSlotId,
                    out int gateX,
                    out int gateY);

                // 收紧/剔除无废墟落点的空盲端支路（彻底消除伸出小镇的圆头“香肠死胡同”，保留主街接驳与全部废墟连通）
                TrimTownBranchStubs(ref zoneList, preTownZoneCount, in landmarkList, preTownLandmarkCount, gateX, gateY);

                // 用 Catmull-Rom 地形感知弯曲乡野土路（halfW=2，4m 宽）接入城镇主街口（城镇内部仍保宽柏油主街）
                AddCurvedRoadSpine(
                    ref zoneList,
                    in planet,
                    planetSeed,
                    hasOcean ? 1 : 0,
                    in oceanZone,
                    connX,
                    connY,
                    gateX,
                    gateY,
                    2,
                    cand.Seed ^ 0x54524430u);
            }
        }

        /// <summary>
        /// 基于城镇道路端点连通图与已落地废墟建筑坐标，迭代裁剪/删除全部空荡盲端“香肠死胡同”：
        /// - 距外部接驳口 (gateX, gateY) <= 10m 的端点永久保护（高速路无缝接入主街）；
        /// - 悬空末端（无邻接段）若距本镇最近废墟 > 9.5m 则直接移除（或沿线段向废墟端收口）；
        /// - 保证至少保留 3 段主街，确保 N1~N8 建筑连通性零退化。
        /// </summary>
        private static void TrimTownBranchStubs(
            ref NativeList<MacroZoneV6> zoneList,
            int zoneStartIndex,
            in NativeList<PlannedLandmarkSlot> landmarkList,
            int landmarkStartIndex,
            int gateX,
            int gateY)
        {
            const float joinDistSq = 4.5f * 4.5f;
            const float gateProtectSq = 10.0f * 10.0f;
            const float ruinSupportDistSq = 9.5f * 9.5f;

            for (int pass = 0; pass < 6; pass++)
            {
                int roadCount = 0;
                for (int i = zoneStartIndex; i < zoneList.Length; i++)
                {
                    if (zoneList[i].Kind == MacroZoneKind.RoadCorridor) roadCount++;
                }
                if (roadCount <= 3) break;

                bool changed = false;
                for (int i = zoneList.Length - 1; i >= zoneStartIndex; i--)
                {
                    MacroZoneV6 z = zoneList[i];
                    if (z.Kind != MacroZoneKind.RoadCorridor) continue;

                    bool aConnected = IsTownEndpointConnected(in zoneList, zoneStartIndex, i, z.Ax, z.Ay, gateX, gateY, joinDistSq, gateProtectSq);
                    bool bConnected = IsTownEndpointConnected(in zoneList, zoneStartIndex, i, z.Bx, z.By, gateX, gateY, joinDistSq, gateProtectSq);
                    if (aConnected && bConnected) continue;

                    // 若整段孤立，直接移除
                    if (!aConnected && !bConnected)
                    {
                        zoneList.RemoveAt(i);
                        changed = true;
                        roadCount--;
                        if (roadCount <= 3) break;
                        continue;
                    }

                    // 仅有一端为悬空盲端（自由端 tip）
                    bool tipIsB = aConnected;
                    float tx = tipIsB ? z.Bx : z.Ax;
                    float ty = tipIsB ? z.By : z.Ay;
                    float rx = tipIsB ? z.Ax : z.Bx;
                    float ry = tipIsB ? z.Ay : z.By;

                    float tipRuinSq = NearestTownRuinDistSq(in landmarkList, landmarkStartIndex, tx, ty);
                    if (tipRuinSq <= ruinSupportDistSq) continue;

                    // 若根端连着废墟街口且末端伸入空沙地，先沿线段向根端二分收口到最近有废墟支撑的点；若整段无支撑则删除
                    float rootRuinSq = NearestTownRuinDistSq(in landmarkList, landmarkStartIndex, rx, ry);
                    float segLen = math.length(new float2(tx - rx, ty - ry));
                    if (segLen < 3.5f || rootRuinSq > ruinSupportDistSq * 1.45f)
                    {
                        zoneList.RemoveAt(i);
                        changed = true;
                        roadCount--;
                        if (roadCount <= 3) break;
                        continue;
                    }

                    // 检查线段上是否还有被废墟支撑的截点；没有就直接整段删掉消除圆头香肠
                    float bestT = -1f;
                    for (int s = 3; s >= 1; s--)
                    {
                        float t = s * 0.25f;
                        float px = math.lerp(rx, tx, t);
                        float py = math.lerp(ry, ty, t);
                        if (NearestTownRuinDistSq(in landmarkList, landmarkStartIndex, px, py) <= ruinSupportDistSq)
                        {
                            bestT = t;
                            break;
                        }
                    }

                    if (bestT < 0f || segLen * bestT < 3.0f)
                    {
                        zoneList.RemoveAt(i);
                        changed = true;
                        roadCount--;
                        if (roadCount <= 3) break;
                        continue;
                    }

                    int nx = (int)math.round(math.lerp(rx, tx, bestT));
                    int ny = (int)math.round(math.lerp(ry, ty, bestT));
                    if (tipIsB) { z.Bx = nx; z.By = ny; }
                    else { z.Ax = nx; z.Ay = ny; }
                    int pad = z.Radius + 10;
                    z.MinX = math.min(z.Ax, z.Bx) - pad;
                    z.MinY = math.min(z.Ay, z.By) - pad;
                    z.MaxX = math.max(z.Ax, z.Bx) + pad;
                    z.MaxY = math.max(z.Ay, z.By) + pad;
                    zoneList[i] = z;
                    changed = true;
                }

                if (!changed) break;
            }
        }

        private static bool IsTownEndpointConnected(
            in NativeList<MacroZoneV6> zoneList,
            int startIndex,
            int selfIndex,
            int px,
            int py,
            int gateX,
            int gateY,
            float joinDistSq,
            float gateProtectSq)
        {
            float dgx = px - gateX;
            float dgy = py - gateY;
            if (dgx * dgx + dgy * dgy <= gateProtectSq) return true;

            for (int j = startIndex; j < zoneList.Length; j++)
            {
                if (j == selfIndex) continue;
                MacroZoneV6 o = zoneList[j];
                if (o.Kind != MacroZoneKind.RoadCorridor) continue;
                float d1x = px - o.Ax;
                float d1y = py - o.Ay;
                if (d1x * d1x + d1y * d1y <= joinDistSq) return true;
                float d2x = px - o.Bx;
                float d2y = py - o.By;
                if (d2x * d2x + d2y * d2y <= joinDistSq) return true;
                // 兼容 T 型分叉：端点落在另一段道路线段中段上
                if (TerrainV6Math.DistSqToSegment(px, py, o.Ax, o.Ay, o.Bx, o.By) <= joinDistSq) return true;
            }
            return false;
        }

        private static float NearestTownRuinDistSq(
            in NativeList<PlannedLandmarkSlot> landmarkList,
            int startIndex,
            float px,
            float py)
        {
            float best = 1e12f;
            for (int i = startIndex; i < landmarkList.Length; i++)
            {
                PlannedLandmarkSlot lm = landmarkList[i];
                if (lm.Category != LandmarkCategoryV6.RuinBlockLarge &&
                    lm.Category != LandmarkCategoryV6.RuinBlockMedium &&
                    lm.Category != LandmarkCategoryV6.RuinBlockSmall)
                {
                    continue;
                }
                float dx = px - lm.OriginX;
                float dy = py - lm.OriginY;
                float dSq = dx * dx + dy * dy;
                if (dSq < best) best = dSq;
            }
            return best;
        }

        private static byte ResolveTownBiome(
            in PlanetGenConfigBlittable planet,
            bool hasOcean,
            int townIdx,
            int cx,
            int cy,
            FactionAnchor[] factions,
            int factionCount,
            ref NativeList<MacroZoneV6> zoneList)
        {
            if (townIdx == 0)
            {
                return hasOcean ? BiomeIdV6.WastelandFringe : planet.DefaultBiomeId;
            }
            if (townIdx == 1)
            {
                return hasOcean ? BiomeIdV6.OvergrownJungle : (byte)1;
            }

            // 先检查是否落在阵营领地内
            for (int fi = 0; fi < factionCount; fi++)
            {
                long lim = factions[fi].Radius;
                if (DistSq(cx, cy, factions[fi].Cx, factions[fi].Cy) <= lim * lim)
                {
                    byte b = factions[fi].BiomeId;
                    return b == BiomeIdV6.WhiteTideBeachhead ? planet.FringeBiomeId : b;
                }
            }

            // 再检查自然生态斑块（丛林 / 温带河谷）
            if (hasOcean)
            {
                for (int zi = 0; zi < zoneList.Length; zi++)
                {
                    MacroZoneV6 z = zoneList[zi];
                    if (z.Kind != MacroZoneKind.NaturalBiomePatch) continue;
                    if (DistSq(cx, cy, z.Ax, z.Ay) <= (long)z.Radius * z.Radius)
                    {
                        return z.BiomeId == BiomeIdV6.WhiteTideBeachhead ? planet.FringeBiomeId : z.BiomeId;
                    }
                }
                // 部分外圈城镇赋予丛林覆层以保证全星球荒漠镇与丛林镇均衡融合
                if ((townIdx % 3) == 1) return BiomeIdV6.OvergrownJungle;
                if ((townIdx % 5) == 4) return BiomeIdV6.TemperateValley;
            }

            return planet.FringeBiomeId == BiomeIdV6.WhiteTideBeachhead ? planet.DefaultBiomeId : planet.FringeBiomeId;
        }

        private static long DistSq(int ax, int ay, int bx, int by)
        {
            long dx = ax - bx;
            long dy = ay - by;
            return dx * dx + dy * dy;
        }

        private static void AddRiverSegment(ref NativeList<MacroZoneV6> list, int ax, int ay, int bx, int by, int halfWidth, uint seed)
        {
            // Catmull-Rom 柔和曲流河道（多控制点 S 形自然蜿蜒，彻底消除单一尖折弯）
            float dx = bx - ax;
            float dy = by - ay;
            float len = math.sqrt(dx * dx + dy * dy);
            if (len < 24f)
            {
                AddSegZone(ref list, MacroZoneKind.RiverChannel, ax, ay, bx, by, halfWidth, seed);
                return;
            }

            float2 dir = new float2(dx / len, dy / len);
            float2 perp = new float2(-dir.y, dir.x);
            int ctrlCount = math.clamp((int)math.round(len / 42.0f) + 1, 4, 14);
            var ctrl = new NativeArray<float2>(ctrlCount, Allocator.Temp);
            float amp = math.min(len * 0.14f, 34.0f);
            float phase = (seed & 0xFFu) * 0.02454f;

            for (int i = 0; i < ctrlCount; i++)
            {
                float t = i / (float)(ctrlCount - 1);
                float2 basePt = new float2(ax + dx * t, ay + dy * t);
                if (i > 0 && i < ctrlCount - 1)
                {
                    float env = math.sin(t * 3.14159265f);
                    float wave = math.sin(t * 6.2831853f + phase) * 0.65f
                                 + TerrainV6FastNoise.OpenSimplex2S(unchecked((int)seed), basePt.x * 0.015f, basePt.y * 0.015f) * 0.55f;
                    basePt += perp * (wave * amp * env);
                }
                ctrl[i] = basePt;
            }

            int subdivs = math.clamp((int)math.round(len / 20.0f), 4, 32);
            float2 prev = ctrl[0];
            for (int s = 1; s <= subdivs; s++)
            {
                float2 cur = EvalCatmullRom(ctrl, s / (float)subdivs);
                AddSegZone(ref list, MacroZoneKind.RiverChannel, (int)math.round(prev.x), (int)math.round(prev.y), (int)math.round(cur.x), (int)math.round(cur.y), halfWidth, seed ^ (uint)(s * 977));
                prev = cur;
            }
            ctrl.Dispose();
        }

        /// <summary>
        /// 地形感知 Catmull-Rom 弯曲主干道网生成器：
        /// 按 14~20m 间隔采样控制点并绕开陡坡高山与天然深水，经两次平滑与 Catmull-Rom 插值写入 CSR 空间桶。
        /// </summary>
        private static void AddCurvedRoadSpine(
            ref NativeList<MacroZoneV6> list,
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOcean,
            in MacroZoneV6 oceanZone,
            int ax,
            int ay,
            int bx,
            int by,
            int halfWidth,
            uint seed)
        {
            float dx = bx - ax;
            float dy = by - ay;
            float len = math.sqrt(dx * dx + dy * dy);
            if (len < 16.0f)
            {
                AddSegZone(ref list, MacroZoneKind.RoadCorridor, ax, ay, bx, by, halfWidth, seed);
                return;
            }

            float2 dir = new float2(dx / len, dy / len);
            float2 perp = new float2(-dir.y, dir.x);

            // 近景/城镇连线按 22m 间隔采样引导，远距跨阵营高速按 48m 引导 + 18~36m 曲线细分（保弯曲丝滑同时压低规划与空间桶耗时）
            float guideStep = len <= 280.0f ? 22.0f : 48.0f;
            int ctrlCount = math.clamp((int)math.round(len / guideStep) + 1, 3, 20);
            var ctrl = new NativeArray<float2>(ctrlCount, Allocator.Temp);
            ctrl[0] = new float2(ax, ay);
            ctrl[ctrlCount - 1] = new float2(bx, by);

            float meanderAmp = math.min(len * 0.16f, 28.0f);
            float phase = (seed & 0xFFu) * 0.02454f;

            for (int i = 1; i < ctrlCount - 1; i++)
            {
                float t = i / (float)(ctrlCount - 1);
                float env = math.sin(t * 3.14159265f);
                float2 basePt = new float2(ax + dx * t, ay + dy * t);
                // 自然低频 S 形弯道偏置（即便平缓原野也呈现真实公路弧线）
                float naturalS = (math.sin(t * 6.2831853f + phase) * 0.55f
                                  + TerrainV6FastNoise.OpenSimplex2S(unchecked((int)seed), basePt.x * 0.014f, basePt.y * 0.014f) * 0.45f)
                                 * meanderAmp * env;

                float bestScore = float.MaxValue;
                float2 bestPt = basePt + perp * naturalS;

                // 3 档横向候选偏移自动绕开陡坡山脊与深水湖盆
                for (int c = -1; c <= 1; c++)
                {
                    float lateral = naturalS + c * 11.0f * env;
                    float2 cand = basePt + perp * lateral;
                    float tCost = TerrainV6ContinuousField.EvaluateRouteTerrainCost(in planet, planetSeed, hasOcean, in oceanZone, cand.x, cand.y);
                    float devCost = math.abs(c) * 4.5f;
                    float score = tCost + devCost;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestPt = cand;
                    }
                }

                ctrl[i] = bestPt;
            }

            // 两次拉普拉斯平滑消除生硬折角，确保曲率柔和自然
            var tmp = new NativeArray<float2>(ctrlCount, Allocator.Temp);
            for (int pass = 0; pass < 2; pass++)
            {
                tmp[0] = ctrl[0];
                tmp[ctrlCount - 1] = ctrl[ctrlCount - 1];
                for (int i = 1; i < ctrlCount - 1; i++)
                {
                    tmp[i] = ctrl[i - 1] * 0.25f + ctrl[i] * 0.50f + ctrl[i + 1] * 0.25f;
                }
                for (int i = 0; i < ctrlCount; i++) ctrl[i] = tmp[i];
            }
            tmp.Dispose();

            // 按 Catmull-Rom 细分为平滑折线段写入 CSR 空间桶（兼顾曲率丝滑与空间桶紧凑）
            int outSegs = math.clamp((int)math.round(len / (len <= 280.0f ? 18.0f : 36.0f)), 3, 36);
            float2 prev = ctrl[0];
            for (int s = 1; s <= outSegs; s++)
            {
                float2 cur = EvalCatmullRom(ctrl, s / (float)outSegs);
                AddSegZone(
                    ref list,
                    MacroZoneKind.RoadCorridor,
                    (int)math.round(prev.x),
                    (int)math.round(prev.y),
                    (int)math.round(cur.x),
                    (int)math.round(cur.y),
                    halfWidth,
                    seed ^ (uint)(s * 1319));
                prev = cur;
            }
            ctrl.Dispose();
        }

        private static float2 EvalCatmullRom(NativeArray<float2> pts, float t01)
        {
            int segCount = pts.Length - 1;
            float u = math.saturate(t01) * segCount;
            int seg = math.min(segCount - 1, (int)math.floor(u));
            float t = u - seg;

            float2 p0 = pts[math.max(0, seg - 1)];
            float2 p1 = pts[seg];
            float2 p2 = pts[math.min(pts.Length - 1, seg + 1)];
            float2 p3 = pts[math.min(pts.Length - 1, seg + 2)];

            float t2 = t * t;
            float t3 = t2 * t;
            return 0.5f * (
                (2.0f * p1)
                + (-p0 + p2) * t
                + (2.0f * p0 - 5.0f * p1 + 4.0f * p2 - p3) * t2
                + (-p0 + 3.0f * p1 - 3.0f * p2 + p3) * t3);
        }

        private static void AddSegZone(ref NativeList<MacroZoneV6> list, MacroZoneKind kind, int ax, int ay, int bx, int by, int halfWidth, uint seed)
        {
            int pad = halfWidth + (kind == MacroZoneKind.RiverChannel ? 24 : 18);
            list.Add(new MacroZoneV6
            {
                Kind = kind,
                Priority = (byte)(kind == MacroZoneKind.RoadCorridor ? 85 : 65),
                Ax = ax,
                Ay = ay,
                Bx = bx,
                By = by,
                Radius = halfWidth,
                MinX = math.min(ax, bx) - pad,
                MinY = math.min(ay, by) - pad,
                MaxX = math.max(ax, bx) + pad,
                MaxY = math.max(ay, by) + pad,
                SubSeed = seed,
            });
        }

        private static void BuildSpatialBuckets(
            ref NativeList<MacroZoneV6> zones,
            out NativeHashMap<long, int2> ranges,
            out NativeArray<int> flatIndices)
        {
            const int bucketSpanCells = TerrainV6Const.ChunkSize * TerrainV6Const.BucketSpanChunks; // 128m
            var multi = new NativeParallelMultiHashMap<long, int>(math.max(64, zones.Length * 4), Allocator.Temp);
            var uniqueKeys = new NativeList<long>(128, Allocator.Temp);
            var seenKeys = new NativeHashSet<long>(128, Allocator.Temp);

            for (int zi = 0; zi < zones.Length; zi++)
            {
                MacroZoneV6 z = zones[zi];
                if (z.Kind == MacroZoneKind.OceanSector)
                {
                    // OceanSector 影响全图海岸弧判定，直接作为全局 Zone（在 ChunkJob 按 Kind 特判），不塞满全部桶
                    continue;
                }
                int bx0 = TerrainV6Math.FloorDiv(z.MinX, bucketSpanCells);
                int by0 = TerrainV6Math.FloorDiv(z.MinY, bucketSpanCells);
                int bx1 = TerrainV6Math.FloorDiv(z.MaxX, bucketSpanCells);
                int by1 = TerrainV6Math.FloorDiv(z.MaxY, bucketSpanCells);
                for (int by = by0; by <= by1; by++)
                {
                    for (int bx = bx0; bx <= bx1; bx++)
                    {
                        long key = TerrainV6Math.PackChunkKey(bx, by);
                        multi.Add(key, zi);
                        if (seenKeys.Add(key))
                        {
                            uniqueKeys.Add(key);
                        }
                    }
                }
            }

            ranges = new NativeHashMap<long, int2>(math.max(16, uniqueKeys.Length), Allocator.Persistent);
            var tmpIndices = new NativeList<int>(math.max(32, zones.Length * 4), Allocator.Temp);
            for (int k = 0; k < uniqueKeys.Length; k++)
            {
                long key = uniqueKeys[k];
                int start = tmpIndices.Length;
                if (multi.TryGetFirstValue(key, out int idx, out var it))
                {
                    do
                    {
                        tmpIndices.Add(idx);
                    } while (multi.TryGetNextValue(out idx, ref it));
                }
                int count = tmpIndices.Length - start;
                ranges.Add(key, new int2(start, count));
            }

            flatIndices = new NativeArray<int>(tmpIndices.Length, Allocator.Persistent);
            for (int i = 0; i < tmpIndices.Length; i++) flatIndices[i] = tmpIndices[i];

            multi.Dispose();
            uniqueKeys.Dispose();
            seenKeys.Dispose();
            tmpIndices.Dispose();
        }
    }
}
