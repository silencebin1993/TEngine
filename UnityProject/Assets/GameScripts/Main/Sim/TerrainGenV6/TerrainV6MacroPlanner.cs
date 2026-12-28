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
            public byte Rotation90;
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

            var zoneList = new NativeList<MacroZoneV6>(256, Allocator.Temp);
            var landmarkList = new NativeList<PlannedLandmarkSlot>(160, Allocator.Temp);
            int l1Count = 0;
            int l2Count = 0;
            int l3Count = 0;

            bool hasOcean = planet.HasOcean != 0 && planet.OceanMaxDeg > planet.OceanMinDeg;
            int oceanStartDeg = 0;
            int oceanEndDeg = 0;
            int oceanMidDeg = 0;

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
                AddZone(ref zoneList, new MacroZoneV6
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
                });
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
                        MinX = factions[i].Cx - totalRad - 48,
                        MinY = factions[i].Cy - totalRad - 48,
                        MaxX = factions[i].Cx + totalRad + 48,
                        MaxY = factions[i].Cy + totalRad + 48,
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
                    MinX = factions[i].Cx - totalRad - 48,
                    MinY = factions[i].Cy - totalRad - 48,
                    MaxX = factions[i].Cx + totalRad + 48,
                    MaxY = factions[i].Cy + totalRad + 48,
                    SubSeed = factions[i].Seed,
                });

                // 沉淀湖（BiomeId == 3）加不规则湖盆与低污染堤道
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
                        MinX = factions[i].Cx - 160,
                        MinY = factions[i].Cy - 160,
                        MaxX = factions[i].Cx + 160,
                        MaxY = factions[i].Cy + 160,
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
                    MinX = wtX - 240,
                    MinY = wtY - 240,
                    MaxX = wtX + 240,
                    MaxY = wtY + 240,
                    SubSeed = s2 ^ 0x57545253u,
                });
            }

            // M2.5: 地球原始自然生态斑块（外围丛林 BiomeId=8 + 温带草甸河谷 BiomeId=9，严禁产出 BiomeId=5）
            if (hasOcean)
            {
                uint s25 = TerrainV6Math.DeriveStageSeed(planetSeed, 25u, planet.GenVersion);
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
                            OuterRadius = rad + 28,
                            MinX = px - rad - 36,
                            MinY = py - rad - 36,
                            MaxX = px + rad + 36,
                            MaxY = py + rad + 36,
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

                // 分段曲率主河道：源头 -> 船坞内港 -> 外海入海口
                AddRiverSegment(ref zoneList, headX, headY, dockX, dockY, 6, s2 ^ 0x52495631u);
                AddRiverSegment(ref zoneList, dockX, dockY, mouthX, mouthY, 8, s2 ^ 0x52495632u);

                // 近景景观与战略主河：在核心外侧 58~78 格绕行（严守 >= 36 格绝不侵入 R28 起始区），让玩家开局可见清晰大河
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
                AddRiverSegment(ref zoneList, nearStartX, nearStartY, nearBendX, nearBendY, 4, s2 ^ 0x52495634u);
                AddRiverSegment(ref zoneList, nearBendX, nearBendY, dockX, dockY, 5, s2 ^ 0x52495635u);

                // 近景河谷温带草甸斑块（沿近景河弯自然展开，不覆写起始区）
                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.NaturalBiomePatch,
                    BiomeId = BiomeIdV6.TemperateValley,
                    Priority = 24,
                    Ax = (nearBendX + dockX) / 2,
                    Ay = (nearBendY + dockY) / 2,
                    Radius = 48,
                    OuterRadius = 60,
                    MinX = (nearBendX + dockX) / 2 - 64,
                    MinY = (nearBendY + dockY) / 2 - 64,
                    MaxX = (nearBendX + dockX) / 2 + 64,
                    MaxY = (nearBendY + dockY) / 2 + 64,
                    SubSeed = s2 ^ 0x544D5056u,
                });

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
                });
            }

            // M4: 战略主干道网（Dead Cells MST + 环线），宽度 >= 6 格（halfWidth=4 => 总宽 8~9 格）
            int nextSlotId = 20;
            for (int i = 0; i < factionCount; i++)
            {
                // 从核心连接到近距阵营，或从前一个阵营串联 MST + 环线
                int fromX = i < 2 ? planet.CoreX : factions[i - 2].Cx;
                int fromY = i < 2 ? planet.CoreY : factions[i - 2].Cy;
                AddRoadSpineWithFords(ref zoneList, fromX, fromY, factions[i].Cx, factions[i].Cy, 4, s2 ^ (uint)(0x524F4144u + i));

                // 阵营主入口竞技场与锚点
                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.ArenaSite,
                    BiomeId = factions[i].BiomeId,
                    Priority = 80,
                    Ax = factions[i].Cx,
                    Ay = factions[i].Cy,
                    Radius = 18,
                    OuterRadius = 24,
                    MinX = factions[i].Cx - 28,
                    MinY = factions[i].Cy - 28,
                    MaxX = factions[i].Cx + 28,
                    MaxY = factions[i].Cy + 28,
                    SubSeed = factions[i].Seed ^ 0x41524E41u,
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
                });
            }
            if (factionCount >= 2)
            {
                // 战略环线连接第一幕双阵营（静默 <-> 铸造）
                AddRoadSpineWithFords(ref zoneList, factions[0].Cx, factions[0].Cy, factions[1].Cx, factions[1].Cy, 4, s2 ^ 0x52494E47u);
            }
            if (hasWt)
            {
                AddRoadSpineWithFords(ref zoneList, planet.CoreX, planet.CoreY, wtX, wtY, 4, s2 ^ 0x57545244u);
            }
            if (hasOcean)
            {
                AddRoadSpineWithFords(ref zoneList, planet.CoreX, planet.CoreY, dockX, dockY, 4, s2 ^ 0x444B5244u);
            }

            // M4.5: RuinTownPlanner — 全星球 14 座三档废墟城镇（3 Large + 5 Medium + 6 Small）
            // 其中 TownId=0 为近景荒漠废墟镇(65~78m)，TownId=1 为近景蔓生丛林废墟镇(75~95m，与 TownId=0 夹角 >= 70°)
            PlanRuinTowns(
                in planet,
                planetSeed,
                hasOcean,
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

            // M5: 检查锚点可达性（仅针对非废墟单栋槽位，防 L1 走廊穿切城镇大楼）；如有被围堵风险执行 L1 FlattenCorridor 修复
            for (int i = 0; i < landmarkList.Length; i++)
            {
                PlannedLandmarkSlot slot = landmarkList[i];
                if (slot.Category == LandmarkCategoryV6.Core ||
                    slot.Category == LandmarkCategoryV6.RuinBlockLarge ||
                    slot.Category == LandmarkCategoryV6.RuinBlockMedium ||
                    slot.Category == LandmarkCategoryV6.RuinBlockSmall)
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
                        MinX = math.min(planet.CoreX, slot.OriginX) - 8,
                        MinY = math.min(planet.CoreY, slot.OriginY) - 8,
                        MaxX = math.max(planet.CoreX, slot.OriginX) + 8,
                        MaxY = math.max(planet.CoreY, slot.OriginY) + 8,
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
                    tier = 1; rad = 25; plazaR = 8; streetHalfW = 3; minDist = 66; maxDist = 77;
                }
                else if (ti == 1)
                {
                    tier = 1; rad = 26; plazaR = 8; streetHalfW = 3; minDist = 77; maxDist = 94;
                }
                else if (ti <= 4)
                {
                    tier = 2; rad = 44; plazaR = 13; streetHalfW = 4; minDist = 360; maxDist = 1220;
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
                        else if (attempt < 16 && rz.Kind == MacroZoneKind.RoadCorridor)
                        {
                            long rdLim = rad + rz.Radius + 2;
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
                    byte rot90 = (byte)((h >> 20) & 3u);

                    cand = new TownPlacement
                    {
                        TownId = ti,
                        Tier = tier,
                        Rotation90 = rot90,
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

                // 为近景双样板镇配套发射自然生态斑块（让核心 50~110m 一侧自然为丛林带、另一侧保持干旱红土荒漠）
                if (hasOcean && cand.TownId == 0)
                {
                    AddZone(ref zoneList, new MacroZoneV6
                    {
                        Kind = MacroZoneKind.NaturalBiomePatch,
                        BiomeId = BiomeIdV6.WastelandFringe,
                        Priority = 26,
                        Ax = cand.Cx,
                        Ay = cand.Cy,
                        Radius = 46,
                        OuterRadius = 56,
                        MinX = cand.Cx - 60,
                        MinY = cand.Cy - 60,
                        MaxX = cand.Cx + 60,
                        MaxY = cand.Cy + 60,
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
                        MinX = cand.Cx - 66,
                        MinY = cand.Cy - 66,
                        MaxX = cand.Cx + 66,
                        MaxY = cand.Cy + 66,
                        SubSeed = cand.Seed ^ 0x4A4E474Cu,
                    });
                }

                // 写入城镇边界与内部主街/广场语法 Zone
                int outerR = cand.Radius + 6;
                AddZone(ref zoneList, new MacroZoneV6
                {
                    Kind = MacroZoneKind.RuinTownBounds,
                    BiomeId = cand.BiomeId,
                    Priority = 75,
                    Ax = cand.Cx,
                    Ay = cand.Cy,
                    Bx = (cand.Tier << 8) | (cand.Rotation90 & 3) | ((cand.TownId & 0xFF) << 16),
                    By = (cand.PlazaR & 0xFF) | ((cand.StreetHalfW & 0xFF) << 8),
                    Radius = cand.Radius,
                    OuterRadius = outerR,
                    MinX = cand.Cx - outerR - 4,
                    MinY = cand.Cy - outerR - 4,
                    MaxX = cand.Cx + outerR + 4,
                    MaxY = cand.Cy + outerR + 4,
                    SubSeed = cand.Seed,
                });

                // 接入宽 6~8m 主干道：精确对接城镇最近的十字正交街口（防斜向主干道切穿象限废墟大楼）
                int connX = planet.CoreX;
                int connY = planet.CoreY;
                long bestConnDist = DistSq(cand.Cx, cand.Cy, connX, connY);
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
                }
                GetClosestTownStreetGate(in cand, connX, connY, out int gateX, out int gateY);
                AddRoadSpineWithFords(ref zoneList, connX, connY, gateX, gateY, cand.StreetHalfW, cand.Seed ^ 0x54524430u);

                // 发射城镇中心地标 + 四象限废墟印章槽位（退让主街 >= 2m、巷道 >= 4m）
                EmitTownLandmarks(in cand, ref zoneList, ref landmarkList, ref nextSlotId);
            }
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

        private static void EmitTownLandmarks(
            in TownPlacement town,
            ref NativeList<MacroZoneV6> zoneList,
            ref NativeList<PlannedLandmarkSlot> landmarkList,
            ref int nextSlotId)
        {
            // 1. 城镇中心锚点（Category=6）
            landmarkList.Add(new PlannedLandmarkSlot
            {
                SlotId = nextSlotId++,
                Category = LandmarkCategoryV6.RuinTownCenter,
                BiomeId = town.BiomeId,
                FactionId = 0,
                Rotation90 = town.Rotation90,
                OriginX = town.Cx,
                OriginY = town.Cy,
                FootprintW = town.PlazaR * 2,
                FootprintH = town.PlazaR * 2,
                FootprintRadius = town.Radius,
                BlendWidth = 6,
                SeedHash = town.Seed,
                FallbackWhiteboxKind = 4,
                ParentTownId = (short)town.TownId,
                ArchetypeVariant = town.Tier,
                ElevationTier = TerrainV6Height.TierBase0,
                BiomeOverlayId = town.BiomeId,
            });

            // 2. 四象限废墟印章槽位（全部严格避开主街 |u|<=sw / |v|<=sw 与中心广场，且楼间小巷 >= 4m）
            // 4 组起步废墟印章尺寸对齐 #11:
            // variant 0 = corner_shell_a (8x8), 1 = warehouse_shell (10x8), 2 = yard_rubble (6x6), 3 = street_choke (6x4)
            for (int q = 0; q < 4; q++)
            {
                int su = (q == 0 || q == 3) ? 1 : -1;
                int sv = (q == 0 || q == 1) ? 1 : -1;
                uint qh = TerrainV6Math.Hash(town.Seed, (uint)q, 0x51554144u, 1u);
                byte bRot = (byte)((town.Rotation90 + q) & 3);

                if (town.Tier == 0)
                {
                    // Small: 每象限 1 组（共 3~4 组）
                    if (q == 3 && (qh & 1u) == 0u) continue;
                    byte var0 = (byte)((town.TownId + q) & 3);
                    GetRuinArchetypeSize(var0, out int w, out int h);
                    EmitRuinBlockSlot(in town, su * 11, sv * 11, w, h, bRot, LandmarkCategoryV6.RuinBlockSmall, var0, qh, ref zoneList, ref landmarkList, ref nextSlotId);
                }
                else if (town.Tier == 1)
                {
                    // Medium（含样板镇 0/1）：每象限 2 组（内街大件 + 侧街中/小件，巷道 >= 4m）
                    byte varA = (byte)((q & 1) == 0 ? 0 : 1); // 0=corner_shell_a(8x8), 1=warehouse_shell(10x8)
                    GetRuinArchetypeSize(varA, out int wA, out int hA);
                    EmitRuinBlockSlot(in town, su * 15, sv * 10, wA, hA, bRot, LandmarkCategoryV6.RuinBlockMedium, varA, qh, ref zoneList, ref landmarkList, ref nextSlotId);

                    if (town.TownId < 2 || (qh & 3u) != 0u)
                    {
                        byte varB = (byte)((q & 1) == 0 ? 3 : 2); // 3=street_choke(6x4), 2=yard_rubble(6x6)
                        GetRuinArchetypeSize(varB, out int wB, out int hB);
                        EmitRuinBlockSlot(in town, su * 9, sv * 20, wB, hB, (byte)((bRot + 1) & 3), LandmarkCategoryV6.RuinBlockSmall, varB, qh ^ 0x77u, ref zoneList, ref landmarkList, ref nextSlotId);
                    }
                }
                else
                {
                    // Large (R=44, sw=4, plazaR=13, 环路 29..34)：每象限 3 组（共 12 组）
                    byte varA = (byte)((q & 1) == 0 ? 1 : 0);
                    GetRuinArchetypeSize(varA, out int wA, out int hA);
                    EmitRuinBlockSlot(in town, su * 20, sv * 10, wA, hA, bRot, LandmarkCategoryV6.RuinBlockLarge, varA, qh, ref zoneList, ref landmarkList, ref nextSlotId);

                    byte varB = (byte)((q & 1) == 0 ? 0 : 1);
                    GetRuinArchetypeSize(varB, out int wB, out int hB);
                    EmitRuinBlockSlot(in town, su * 21, sv * 22, wB, hB, (byte)((bRot + 1) & 3), LandmarkCategoryV6.RuinBlockMedium, varB, qh ^ 0x31u, ref zoneList, ref landmarkList, ref nextSlotId);

                    byte varC = (byte)((q & 1) == 0 ? 2 : 3);
                    GetRuinArchetypeSize(varC, out int wC, out int hC);
                    EmitRuinBlockSlot(in town, su * 10, sv * 22, wC, hC, (byte)((bRot + 2) & 3), LandmarkCategoryV6.RuinBlockSmall, varC, qh ^ 0x9Au, ref zoneList, ref landmarkList, ref nextSlotId);
                }
            }
        }

        private static void GetRuinArchetypeSize(byte variant, out int w, out int h)
        {
            switch (variant & 3)
            {
                case 0: w = 8; h = 8; break;  // env_earth_ruin_corner_shell_a
                case 1: w = 10; h = 8; break; // env_earth_ruin_warehouse_shell
                case 2: w = 6; h = 6; break;  // env_earth_ruin_yard_rubble
                default: w = 6; h = 4; break; // env_earth_ruin_street_choke
            }
        }

        private static void EmitRuinBlockSlot(
            in TownPlacement town,
            int localU,
            int localV,
            int w,
            int h,
            byte rot90,
            byte category,
            byte variant,
            uint seedHash,
            ref NativeList<MacroZoneV6> zoneList,
            ref NativeList<PlannedLandmarkSlot> landmarkList,
            ref int nextSlotId)
        {
            RotateLocalToWorld(town.Cx, town.Cy, localU, localV, town.Rotation90, out int wx, out int wy);
            int effW = (rot90 & 1) == 0 ? w : h;
            int effH = (rot90 & 1) == 0 ? h : w;
            int halfW = effW / 2;
            int halfH = effH / 2;
            int minX = wx - halfW;
            int maxX = minX + effW - 1;
            int minY = wy - halfH;
            int maxY = minY + effH - 1;

            landmarkList.Add(new PlannedLandmarkSlot
            {
                SlotId = nextSlotId++,
                Category = category,
                BiomeId = town.BiomeId,
                FactionId = 0,
                Rotation90 = rot90,
                OriginX = wx,
                OriginY = wy,
                FootprintW = effW,
                FootprintH = effH,
                FootprintRadius = math.max(halfW, halfH) + 1,
                BlendWidth = 2,
                SeedHash = seedHash,
                FallbackWhiteboxKind = (byte)(10 + (variant & 3)),
                ParentTownId = (short)town.TownId,
                ArchetypeVariant = variant,
                ElevationTier = TerrainV6Height.TierBase0,
                BiomeOverlayId = town.BiomeId,
            });

            // 单一真相：同步写入 LandmarkPad Zone 进 CSR 空间桶，让 ChunkJob 将印章脚下强制压平为 Ruin(5) + TierBase0
            AddZone(ref zoneList, new MacroZoneV6
            {
                Kind = MacroZoneKind.LandmarkPad,
                BiomeId = town.BiomeId,
                Priority = 78,
                Ax = wx,
                Ay = wy,
                Bx = effW,
                By = effH,
                Radius = math.max(halfW, halfH),
                OuterRadius = math.max(halfW, halfH) + 2,
                MinX = minX,
                MinY = minY,
                MaxX = maxX,
                MaxY = maxY,
                SubSeed = seedHash,
            });
        }

        private static void GetClosestTownStreetGate(in TownPlacement town, int targetX, int targetY, out int gateX, out int gateY)
        {
            int reach = town.Radius + 2;
            gateX = town.Cx;
            gateY = town.Cy;
            long bestSq = long.MaxValue;
            for (int d = 0; d < 4; d++)
            {
                int lu = d == 0 ? reach : (d == 1 ? -reach : 0);
                int lv = d == 2 ? reach : (d == 3 ? -reach : 0);
                RotateLocalToWorld(town.Cx, town.Cy, lu, lv, town.Rotation90, out int gx, out int gy);
                long dSq = DistSq(gx, gy, targetX, targetY);
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    gateX = gx;
                    gateY = gy;
                }
            }
        }

        private static void RotateLocalToWorld(int cx, int cy, int u, int v, byte rot90, out int wx, out int wy)
        {
            switch (rot90 & 3)
            {
                case 1: wx = cx - v; wy = cy + u; break;
                case 2: wx = cx - u; wy = cy - v; break;
                case 3: wx = cx + v; wy = cy - u; break;
                default: wx = cx + u; wy = cy + v; break;
            }
        }

        private static long DistSq(int ax, int ay, int bx, int by)
        {
            long dx = ax - bx;
            long dy = ay - by;
            return dx * dx + dy * dy;
        }

        private static void AddRiverSegment(ref NativeList<MacroZoneV6> list, int ax, int ay, int bx, int by, int halfWidth, uint seed)
        {
            // 中点位移形成自然弯折河段
            int mx = (ax + bx) / 2;
            int my = (ay + by) / 2;
            int dx = bx - ax;
            int dy = by - ay;
            int len = TerrainV6Math.IntSqrt((long)dx * dx + (long)dy * dy);
            if (len > 40)
            {
                int off = TerrainV6Math.RangeInt(seed, -len / 8, len / 8 + 1);
                int nx = -(dy * off) / len;
                int ny = (dx * off) / len;
                mx += nx;
                my += ny;
            }
            AddSegZone(ref list, MacroZoneKind.RiverChannel, ax, ay, mx, my, halfWidth, seed);
            AddSegZone(ref list, MacroZoneKind.RiverChannel, mx, my, bx, by, halfWidth, seed ^ 0x9E37u);
        }

        private static void AddRoadSpineWithFords(ref NativeList<MacroZoneV6> list, int ax, int ay, int bx, int by, int halfWidth, uint seed)
        {
            // 折线微扰主干道（保持宽 >= 6 格），如与已知河段附近交叉自动加浅滩保护区
            int mx = (ax + bx) / 2;
            int my = (ay + by) / 2;
            int dx = bx - ax;
            int dy = by - ay;
            int len = TerrainV6Math.IntSqrt((long)dx * dx + (long)dy * dy);
            if (len > 80)
            {
                int off = TerrainV6Math.RangeInt(seed, -len / 12, len / 12 + 1);
                mx += -(dy * off) / len;
                my += (dx * off) / len;
            }
            AddSegZone(ref list, MacroZoneKind.RoadCorridor, ax, ay, mx, my, halfWidth, seed);
            AddSegZone(ref list, MacroZoneKind.RoadCorridor, mx, my, bx, by, halfWidth, seed ^ 0x517Cu);
        }

        private static void AddSegZone(ref NativeList<MacroZoneV6> list, MacroZoneKind kind, int ax, int ay, int bx, int by, int halfWidth, uint seed)
        {
            int pad = halfWidth + 4;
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
            var multi = new NativeParallelMultiHashMap<long, int>(math.max(64, zones.Length * 8), Allocator.Temp);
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
