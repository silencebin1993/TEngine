using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    public struct OrganicTownSpec
    {
        public int TownId;
        public byte Tier;       // 0=Small, 1=Medium, 2=Large
        public byte BiomeId;
        public int Cx;
        public int Cy;
        public int Radius;
        public int PlazaR;
        public int StreetHalfW;
        public uint Seed;
    }

    /// <summary>
    /// 废墟城镇有机布局规划器（彻底取代死板 4 象限正交对称城镇）：
    /// - 生成 Catmull-Rom 弯曲主街（6~8m 宽，绝不卡 2.3m 巨像）+ 1~2 条非对称支路（55°~125° 夹角）+ 偏心不规则广场；
    /// - 以轻量确定性 WFC 约束传播 + 泊松盘防重叠摆放废墟建筑印章（0=CornerShell, 1=Warehouse, 2=YardRubble, 3=StreetChoke, 4=OpenClearing）；
    /// - 全部建筑支持任意连续朝向（沿街切线 ±12°）与局部连续基底高程（YawDegrees / GroundY），同步输出 LandmarkPad 防止悬空或穿坡。
    /// </summary>
    public static class TerrainV6TownWfcPlanner
    {
        private const byte StateBitCorner = 1 << 0;
        private const byte StateBitWarehouse = 1 << 1;
        private const byte StateBitRubble = 1 << 2;
        private const byte StateBitChoke = 1 << 3;
        private const byte StateBitOpen = 1 << 4;
        private const byte AllStatesMask = StateBitCorner | StateBitWarehouse | StateBitRubble | StateBitChoke | StateBitOpen;

        private struct StreetSeg
        {
            public float2 A;
            public float2 B;
            public float HalfW;
            public byte IsMain;
        }

        private struct WfcNode
        {
            public float2 Pos;
            public float StreetYawDeg;
            public float DistToStreet;
            public byte Domain;
            public sbyte State; // -1=uncollapsed, 0..3=ruin variant, 4=open clearing
            public uint Hash;
        }

        private struct CommittedBlock
        {
            public float2 Pos;
            public float Radius;
        }

        public static void BuildOrganicTown(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            in OrganicTownSpec town,
            int incomingX,
            int incomingY,
            ref NativeList<MacroZoneV6> zoneList,
            ref NativeList<PlannedLandmarkSlot> landmarkList,
            ref int nextSlotId,
            out int connectGateX,
            out int connectGateY)
        {
            float townBaseH = math.max(0.25f, TerrainV6ContinuousField.EvaluateRawPlainHeight(in planet, planetSeed, town.Cx, town.Cy));

            // 1. 弯曲主街轴线：顺应外部来路方向 ±22°（非 90° 量化），保证高速路顺滑切入主街
            float approachRad = math.atan2(incomingY - town.Cy, incomingX - town.Cx);
            float angJitterDeg = ((town.Seed & 0xFFu) * (1.0f / 255.0f) - 0.5f) * 44.0f;
            float mainAngleRad = approachRad + math.radians(angJitterDeg);
            float mainAngleDeg = NormalizeDeg360(math.degrees(mainAngleRad));
            byte quantRot90 = (byte)(((int)math.round(mainAngleDeg / 90.0f)) & 3);

            math.sincos(mainAngleRad, out float mSin, out float mCos);
            float2 mainDir = new float2(mCos, mSin);
            float2 mainPerp = new float2(-mSin, mCos);
            float2 center = new float2(town.Cx, town.Cy);

            // 构造 5 控制点 S/C 形弯曲主街并按 Catmull-Rom 细分为 8 段平滑折线
            float span = town.Radius + 4.5f;
            float bendAmp = town.Tier == 2 ? 6.5f : (town.Tier == 1 ? 4.4f : 2.8f);
            float bendSign = ((town.Seed >> 8) & 1u) == 0u ? 1.0f : -1.0f;
            float sCurveBias = (((town.Seed >> 9) & 0x3Fu) * (1.0f / 63.0f) - 0.5f) * 2.0f;

            var ctrlMain = new NativeArray<float2>(5, Allocator.Temp);
            ctrlMain[0] = center - mainDir * span + mainPerp * (bendSign * bendAmp * 0.45f);
            ctrlMain[1] = center - mainDir * (span * 0.48f) - mainPerp * (bendSign * bendAmp * 0.55f);
            ctrlMain[2] = center + mainPerp * (bendSign * bendAmp * 0.35f * sCurveBias);
            ctrlMain[3] = center + mainDir * (span * 0.48f) + mainPerp * (bendSign * bendAmp * 0.65f);
            ctrlMain[4] = center + mainDir * span - mainPerp * (bendSign * bendAmp * 0.35f);

            var streetSegs = new NativeList<StreetSeg>(24, Allocator.Temp);
            const int mainSubdivs = 8;
            float2 prevPt = ctrlMain[0];
            float2 gateCandidate0 = ctrlMain[0];
            float2 gateCandidate1 = ctrlMain[4];
            for (int i = 1; i <= mainSubdivs; i++)
            {
                float t = i / (float)mainSubdivs;
                float2 pt = EvalCatmullRomChain(ctrlMain, t);
                // 宽主街两端顺势收口至乡野双辙土路宽度（halfW=2），消除生硬截断的宽矩形柏油端头
                int segHalfW = (i == 1 || i == mainSubdivs)
                    ? math.max(2, town.StreetHalfW - 2)
                    : ((i == 2 || i == mainSubdivs - 1) ? math.max(3, town.StreetHalfW - 1) : town.StreetHalfW);
                streetSegs.Add(new StreetSeg
                {
                    A = prevPt,
                    B = pt,
                    HalfW = segHalfW,
                    IsMain = 1,
                });
                EmitRoadSegZone(ref zoneList, prevPt, pt, segHalfW, town.BiomeId, town.Seed ^ (uint)(0x544D3000 + i));
                prevPt = pt;
            }

            // 2. 生成 1~2 条非对称支路（55°~125° 夹角，从主街不同位置错开分叉）
            int branchCount = town.Tier == 0 ? 1 : 2;
            float branchHalfW = math.max(2.5f, town.StreetHalfW - 0.5f);
            int branchHalfWInt = math.max(3, town.StreetHalfW); // 逻辑道路至少 6m 宽不卡巨像

            float2 plazaCenter = center;
            for (int b = 0; b < branchCount; b++)
            {
                uint bh = TerrainV6Math.Hash(town.Seed, (uint)b, 0x42524E43u, 1u);
                float tAnchor = b == 0
                    ? (0.34f + ((bh & 0x3Fu) * (1.0f / 63.0f)) * 0.14f)
                    : (0.62f + ((bh & 0x3Fu) * (1.0f / 63.0f)) * 0.14f);
                float2 anchorPt = EvalCatmullRomChain(ctrlMain, tAnchor);
                float2 anchorPtNext = EvalCatmullRomChain(ctrlMain, math.min(1.0f, tAnchor + 0.04f));
                float2 localMainDir = math.normalizesafe(anchorPtNext - anchorPt, mainDir);

                float side = b == 0 ? (((bh >> 6) & 1u) == 0u ? 1.0f : -1.0f) : -((((TerrainV6Math.Hash(town.Seed, 0u, 0x42524E43u, 1u) >> 6) & 1u) == 0u) ? 1.0f : -1.0f);
                // 严格落在 55°~125° 非对称夹角区间
                float branchDegOffset = side * (58.0f + (((bh >> 8) & 0xFFu) * (1.0f / 255.0f)) * 64.0f);
                float bRad = math.atan2(localMainDir.y, localMainDir.x) + math.radians(branchDegOffset);
                math.sincos(bRad, out float bSin, out float bCos);
                float2 bDir = new float2(bCos, bSin);
                float2 bPerp = new float2(-bSin, bCos);

                float bLen = town.Radius * (town.Tier == 2 ? 0.96f : 0.92f);
                float curveOff = (((bh >> 16) & 0xFFu) * (1.0f / 255.0f) - 0.5f) * (town.Tier == 2 ? 8.5f : 5.0f);
                float2 p0 = anchorPt;
                float2 p1 = anchorPt + bDir * (bLen * 0.52f) + bPerp * curveOff;
                float2 p2 = anchorPt + bDir * bLen + bPerp * (curveOff * 0.35f);

                if (b == 0)
                {
                    // 不规则广场偏心落在首条支路近中段侧翼（打破死板居中对称）
                    plazaCenter = anchorPt + bDir * math.min(4.2f, town.PlazaR * 0.45f);
                }

                // 3 段柔和弧线写出支路
                float2 prevB = p0;
                for (int s = 1; s <= 3; s++)
                {
                    float u = s / 3.0f;
                    float omt = 1.0f - u;
                    float2 curB = omt * omt * p0 + 2.0f * omt * u * p1 + u * u * p2;
                    streetSegs.Add(new StreetSeg
                    {
                        A = prevB,
                        B = curB,
                        HalfW = branchHalfW,
                        IsMain = 0,
                    });
                    EmitRoadSegZone(ref zoneList, prevB, curB, branchHalfWInt, town.BiomeId, bh ^ (uint)(0x54423000 + s));
                    prevB = curB;
                }
            }

            // 选距外部来路更近的主街端作为外部弯曲高速路的自然接驳口
            float2 incPt = new float2(incomingX, incomingY);
            float2 chosenGate = math.distancesq(gateCandidate0, incPt) <= math.distancesq(gateCandidate1, incPt)
                ? gateCandidate0
                : gateCandidate1;
            connectGateX = (int)math.round(chosenGate.x);
            connectGateY = (int)math.round(chosenGate.y);

            // 3. 写入城镇边界与不规则广场 Zone（供 ChunkJob 与连续高度场柔化，记录 TargetHeight 与广场偏心）
            int outerR = town.Radius + 8;
            int plazaOffX = math.clamp((int)math.round(plazaCenter.x - town.Cx), -15, 15);
            int plazaOffY = math.clamp((int)math.round(plazaCenter.y - town.Cy), -15, 15);
            int packedPlazaMeta = (town.PlazaR & 0xFF)
                                  | ((town.StreetHalfW & 0xFF) << 8)
                                  | (((plazaOffX + 16) & 0x3F) << 16)
                                  | (((plazaOffY + 16) & 0x3F) << 22);
            zoneList.Add(new MacroZoneV6
            {
                Kind = MacroZoneKind.RuinTownBounds,
                BiomeId = town.BiomeId,
                Priority = 75,
                Ax = town.Cx,
                Ay = town.Cy,
                Bx = (town.Tier << 8) | (quantRot90 & 3) | ((town.TownId & 0xFF) << 16),
                By = packedPlazaMeta,
                Radius = town.Radius,
                OuterRadius = outerR,
                MinX = town.Cx - outerR - 32,
                MinY = town.Cy - outerR - 32,
                MaxX = town.Cx + outerR + 32,
                MaxY = town.Cy + outerR + 32,
                SubSeed = town.Seed,
                TargetHeight = townBaseH,
            });

            // 发射城镇中心锚点（Category=6）
            landmarkList.Add(new PlannedLandmarkSlot
            {
                SlotId = nextSlotId++,
                Category = LandmarkCategoryV6.RuinTownCenter,
                BiomeId = town.BiomeId,
                FactionId = 0,
                Rotation90 = quantRot90,
                OriginX = town.Cx,
                OriginY = town.Cy,
                FootprintW = town.PlazaR * 2,
                FootprintH = town.PlazaR * 2,
                FootprintRadius = town.Radius,
                BlendWidth = 8,
                SeedHash = town.Seed,
                FallbackWhiteboxKind = 4,
                ParentTownId = (short)town.TownId,
                ArchetypeVariant = town.Tier,
                ElevationTier = TerrainV6Height.TierBase0,
                BiomeOverlayId = town.BiomeId,
                YawDegrees = mainAngleDeg,
                GroundY = townBaseH,
            });

            // 4. 沿弯曲主街与非对称支路两侧生成错落有机建筑候选点，并做 WFC 域预裁剪
            var nodes = new NativeList<WfcNode>(64, Allocator.Temp);
            int targetNodes = town.Tier == 2 ? 42 : (town.Tier == 1 ? 26 : 16);

            // (a) 沿街双侧错落采样（非对称退距 + 纵向错位）
            for (int si = 0; si < streetSegs.Length && nodes.Length < targetNodes; si++)
            {
                StreetSeg seg = streetSegs[si];
                float2 segVec = seg.B - seg.A;
                float segLen = math.length(segVec);
                if (segLen < 2.0f) continue;
                float2 segDir = segVec / segLen;
                float2 segPerp = new float2(-segDir.y, segDir.x);
                float segYaw = NormalizeDeg360(math.degrees(math.atan2(segDir.x, segDir.y)));

                for (int sideIdx = 0; sideIdx < 2 && nodes.Length < targetNodes; sideIdx++)
                {
                    float sideSign = sideIdx == 0 ? 1.0f : -1.0f;
                    uint nh = TerrainV6Math.Hash(town.Seed, (uint)(si * 4 + sideIdx), 0x5746434Eu, 1u);
                    // 错位沿街位置，绝不左右对称
                    float alongT = 0.25f + ((nh & 0x3Fu) * (1.0f / 63.0f)) * 0.50f;
                    float setback = seg.HalfW + 5.6f + (((nh >> 6) & 0x3Fu) * (1.0f / 63.0f)) * (town.Tier == 2 ? 5.5f : 3.2f);
                    float2 pos = math.lerp(seg.A, seg.B, alongT) + segPerp * (sideSign * setback);

                    TryAddCandidateNode(ref nodes, pos, segYaw, town, plazaCenter, streetSegs, nh);
                }
            }

            // (b) 中大型城镇追加二排外院落有机候选点（泊松环状分布）
            if (town.Tier >= 1)
            {
                int outerSamples = town.Tier == 2 ? 22 : 10;
                for (int oi = 0; oi < outerSamples && nodes.Length < targetNodes + 14; oi++)
                {
                    uint oh = TerrainV6Math.Hash(town.Seed, (uint)oi, 0x4F555452u, 2u);
                    float ang = (oi * 2.39996323f) + ((oh & 0xFFu) * (1.0f / 255.0f)) * 0.45f; // 黄金角分布彻底去对称
                    float rMin = town.PlazaR + 6.5f;
                    float rMax = town.Radius - 3.5f;
                    if (rMax <= rMin) continue;
                    float rad = math.lerp(rMin, rMax, ((oh >> 8) & 0xFFu) * (1.0f / 255.0f));
                    math.sincos(ang, out float os, out float oc);
                    float2 pos = center + new float2(oc * rad, os * rad);

                    float nearestYaw = FindNearestStreetYaw(pos, streetSegs, mainAngleDeg);
                    TryAddCandidateNode(ref nodes, pos, nearestYaw, town, plazaCenter, streetSegs, oh);
                }
            }

            // 5. 轻量确定性 WFC 约束传播 + 最小熵坍缩
            RunDeterministicWfc(ref nodes, town.BiomeId, town.Seed);

            // 5.5 预先规划高架混凝土铁路桥轴线（仅 TownId=1 及全部 Medium/Large 城镇），供第 6 步严格避让防建筑穿刺桥柱/桥面
            bool hasViaduct = town.TownId == 1 || town.Tier >= 1;
            float2 viaOrigin = center;
            float2 vDir = mainDir;
            float2 viaSegA = center;
            float2 viaSegB = center;
            int viaSpanCount = 0;
            float viaYawDeg = mainAngleDeg;
            byte viaRot90 = quantRot90;
            if (hasViaduct)
            {
                // 沿主街一侧微斜 14°~22° 平行展开（偏移 12.5m），既凸显工业高架天际线又避免斜切大楼群
                float viaAngleRad = mainAngleRad + math.radians(((town.Seed >> 13) & 1u) == 0u ? 14.0f : -14.0f);
                math.sincos(viaAngleRad, out float vSin, out float vCos);
                vDir = new float2(vCos, vSin);
                float2 vPerp = new float2(-vSin, vCos);
                viaSpanCount = town.Tier == 2 ? 5 : (town.TownId == 1 ? 4 : 3);
                float viaOffset = ((town.Seed >> 12) & 1u) == 0u ? 12.5f : -12.5f;
                viaOrigin = center + vPerp * viaOffset;
                float halfSpanLen = viaSpanCount * 8.0f + 2.0f;
                viaSegA = viaOrigin - vDir * halfSpanLen;
                viaSegB = viaOrigin + vDir * halfSpanLen;
                viaYawDeg = NormalizeDeg360(math.degrees(math.atan2(-vDir.y, vDir.x)));
                viaRot90 = (byte)(((int)math.round(viaYawDeg / 90.0f)) & 3);
            }

            // 6. 泊松盘防重叠筛选 + 写入任意朝向 PlannedLandmarkSlot（沿街切线 ±12°）与圆形压平 LandmarkPad
            var committed = new NativeList<CommittedBlock>(32, Allocator.Temp);
            int maxBlocks = town.Tier == 2 ? 15 : (town.TownId == 1 ? 14 : (town.Tier == 1 ? 9 : 5));
            int minBlocks = town.Tier == 2 ? 8 : (town.TownId == 1 ? 7 : (town.Tier == 1 ? 5 : 3));

            // 首轮：提交全部 WFC 坍缩为建筑(0..3)的节点
            for (int i = 0; i < nodes.Length && committed.Length < maxBlocks; i++)
            {
                WfcNode nd = nodes[i];
                if (nd.State < 0 || nd.State > 3) continue;
                CommitRuinNode(in planet, planetSeed, in town, townBaseH, nd, (byte)nd.State, hasViaduct, viaSegA, viaSegB, ref committed, ref zoneList, ref landmarkList, ref nextSlotId);
            }

            // 兜底补齐：若随机稀疏导致建筑数少于档位下限，从保留的合法候选点中按泊松盘补齐
            if (committed.Length < minBlocks)
            {
                for (int i = 0; i < nodes.Length && committed.Length < minBlocks; i++)
                {
                    WfcNode nd = nodes[i];
                    if (nd.State != 4) continue;
                    byte fallbackVar = PickFirstValidVariant(nd.Domain, nd.Hash);
                    if (fallbackVar <= 3)
                    {
                        CommitRuinNode(in planet, planetSeed, in town, townBaseH, nd, fallbackVar, hasViaduct, viaSegA, viaSegB, ref committed, ref zoneList, ref landmarkList, ref nextSlotId);
                    }
                }
            }

            // 7. 发射高架铁路桥、铁锈门式龙门吊与严格居中跨主街的双管道桥
            if (hasViaduct)
            {
                float halfSpanIdx = (viaSpanCount - 1) * 0.5f;

                for (int si = 0; si < viaSpanCount; si++)
                {
                    float offsetAlong = (si - halfSpanIdx) * 16.0f;
                    float2 sp = viaOrigin + vDir * offsetAlong;
                    int sx = (int)math.round(sp.x);
                    int sy = (int)math.round(sp.y);
                    float spGroundY = math.max(0.25f, townBaseH);
                    landmarkList.Add(new PlannedLandmarkSlot
                    {
                        SlotId = nextSlotId++,
                        Category = LandmarkCategoryV6.UrbanViaduct,
                        BiomeId = town.BiomeId,
                        FactionId = 0,
                        Rotation90 = viaRot90,
                        OriginX = sx,
                        OriginY = sy,
                        FootprintW = 16,
                        FootprintH = 6,
                        FootprintRadius = 8,
                        BlendWidth = 2,
                        SeedHash = town.Seed ^ (uint)(0x56494100 + si),
                        FallbackWhiteboxKind = 4,
                        ParentTownId = (short)town.TownId,
                        ArchetypeVariant = 0,
                        ElevationTier = TerrainV6Height.TierBase0,
                        BiomeOverlayId = town.BiomeId,
                        YawDegrees = viaYawDeg,
                        GroundY = spGroundY,
                    });

                    // 在高架桥中央/次高段架设 1 座跨骑式铁锈门式龙门吊
                    if (si == viaSpanCount / 2)
                    {
                        landmarkList.Add(new PlannedLandmarkSlot
                        {
                            SlotId = nextSlotId++,
                            Category = LandmarkCategoryV6.UrbanGantryCrane,
                            BiomeId = town.BiomeId,
                            FactionId = 0,
                            Rotation90 = viaRot90,
                            OriginX = sx,
                            OriginY = sy,
                            FootprintW = 9,
                            FootprintH = 8,
                            FootprintRadius = 6,
                            BlendWidth = 2,
                            SeedHash = town.Seed ^ 0x47414E54u,
                            FallbackWhiteboxKind = 4,
                            ParentTownId = (short)town.TownId,
                            ArchetypeVariant = 0,
                            ElevationTier = TerrainV6Height.TierBase0,
                            BiomeOverlayId = town.BiomeId,
                            YawDegrees = viaYawDeg,
                            GroundY = spGroundY,
                        });
                    }
                }

                // 在宽主街上空居中垂直跨越 1~2 座双排锈蚀管道桥（避开高架与所有大楼，双柱落在街边人行道外缘）
                int pipeTarget = (town.TownId == 1 || town.Tier == 2) ? 2 : 1;
                var placedPipes = new NativeList<float2>(2, Allocator.Temp);
                float[] candT = { 0.28f, 0.38f, 0.50f, 0.62f, 0.72f, 0.80f };
                for (int pass = 0; pass < 2 && placedPipes.Length < pipeTarget; pass++)
                {
                    float minViaClear = pass == 0 ? 11.5f : 9.5f;
                    float colClearMargin = pass == 0 ? 0.8f : -0.6f;
                    for (int ci = 0; ci < candT.Length && placedPipes.Length < pipeTarget; ci++)
                    {
                        float tPipe = candT[ci];
                        float2 pPt = EvalCatmullRomChain(ctrlMain, tPipe);
                        float2 pNext = EvalCatmullRomChain(ctrlMain, math.min(1.0f, tPipe + 0.04f));
                        float2 pStreetDir = math.normalizesafe(pNext - pPt, mainDir);
                        float2 pipeSpanDir = new float2(-pStreetDir.y, pStreetDir.x);

                        float dVia = TerrainV6ContinuousField.DistToSegment2D(pPt.x, pPt.y, viaSegA.x, viaSegA.y, viaSegB.x, viaSegB.y, out _, out _);
                        if (dVia < minViaClear) continue;

                        bool tooClosePipe = false;
                        for (int k = 0; k < placedPipes.Length; k++)
                        {
                            if (math.distancesq(pPt, placedPipes[k]) < 15.0f * 15.0f) { tooClosePipe = true; break; }
                        }
                        if (tooClosePipe) continue;

                        float2 colA = pPt - pipeSpanDir * 7.2f;
                        float2 colB = pPt + pipeSpanDir * 7.2f;
                        bool hitBldg = false;
                        for (int c = 0; c < committed.Length; c++)
                        {
                            float lim = committed[c].Radius + colClearMargin;
                            if (lim <= 0f) continue;
                            if (math.distancesq(colA, committed[c].Pos) < lim * lim ||
                                math.distancesq(colB, committed[c].Pos) < lim * lim)
                            {
                                hitBldg = true;
                                break;
                            }
                        }
                        if (hitBldg) continue;

                        placedPipes.Add(pPt);
                        float pipeYawDeg = NormalizeDeg360(math.degrees(math.atan2(-pipeSpanDir.y, pipeSpanDir.x)));
                        byte pipeRot90 = (byte)(((int)math.round(pipeYawDeg / 90.0f)) & 3);
                        landmarkList.Add(new PlannedLandmarkSlot
                        {
                            SlotId = nextSlotId++,
                            Category = LandmarkCategoryV6.UrbanPipeBridge,
                            BiomeId = town.BiomeId,
                            FactionId = 0,
                            Rotation90 = pipeRot90,
                            OriginX = (int)math.round(pPt.x),
                            OriginY = (int)math.round(pPt.y),
                            FootprintW = 15,
                            FootprintH = 3,
                            FootprintRadius = 4,
                            BlendWidth = 1,
                            SeedHash = town.Seed ^ (uint)(0x50495040 + placedPipes.Length),
                            FallbackWhiteboxKind = 4,
                            ParentTownId = (short)town.TownId,
                            ArchetypeVariant = 0,
                            ElevationTier = TerrainV6Height.TierBase0,
                            BiomeOverlayId = town.BiomeId,
                            YawDegrees = pipeYawDeg,
                            GroundY = math.max(0.25f, townBaseH),
                        });
                    }
                }
                placedPipes.Dispose();
            }

            ctrlMain.Dispose();
            streetSegs.Dispose();
            nodes.Dispose();
            committed.Dispose();
        }

        private static void TryAddCandidateNode(
            ref NativeList<WfcNode> nodes,
            float2 pos,
            float streetYawDeg,
            in OrganicTownSpec town,
            float2 plazaCenter,
            in NativeList<StreetSeg> streetSegs,
            uint hash)
        {
            float distCenter = math.length(new float2(pos.x - town.Cx, pos.y - town.Cy));
            if (distCenter > town.Radius - 1.5f) return;

            // 防止候选节点之间过于贴近（最小候选间距 7.2m）
            for (int i = 0; i < nodes.Length; i++)
            {
                if (math.distancesq(pos, nodes[i].Pos) < 7.2f * 7.2f) return;
            }

            // 距最近街道距离 & 计算不规则有机广场边界距离
            float minRoadClear = 1e9f;
            float minDistToRoadEdge = 1e9f;
            for (int s = 0; s < streetSegs.Length; s++)
            {
                float d = TerrainV6ContinuousField.DistToSegment2D(pos.x, pos.y, streetSegs[s].A.x, streetSegs[s].A.y, streetSegs[s].B.x, streetSegs[s].B.y, out _, out _);
                float clear = d - streetSegs[s].HalfW;
                if (clear < minRoadClear) minRoadClear = clear;
                if (clear < minDistToRoadEdge) minDistToRoadEdge = clear;
            }

            float2 dp = pos - plazaCenter;
            float plazaDist = math.length(dp);
            float pAng = math.atan2(dp.y, dp.x);
            float pPhase = (town.Seed & 0xFFu) * 0.02454f;
            float irregPlazaR = town.PlazaR * (1.0f + 0.16f * math.sin(2.0f * pAng + pPhase) + 0.10f * math.cos(3.0f * pAng - pPhase));

            byte domain = StateBitOpen;
            for (byte v = 0; v < 4; v++)
            {
                float r = GetVariantFootprintRadius(v);
                // 严守宽主街与不规则广场净距（留出 2.2m 人行退距，绝不压主街/支路/广场中心）
                if (minRoadClear < r + 2.2f) continue;
                if (plazaDist < irregPlazaR * 0.85f + r) continue;
                if (distCenter + r > town.Radius + 3.5f) continue;
                // StreetChoke(3) 仅允许靠近街肩
                if (v == 3 && minDistToRoadEdge > 7.5f) continue;
                domain |= (byte)(1 << v);
            }

            if ((domain & 0x0F) == 0) return;

            nodes.Add(new WfcNode
            {
                Pos = pos,
                StreetYawDeg = streetYawDeg,
                DistToStreet = minDistToRoadEdge,
                Domain = domain,
                State = -1,
                Hash = hash,
            });
        }

        private static void RunDeterministicWfc(ref NativeList<WfcNode> nodes, byte biomeId, uint townSeed)
        {
            int n = nodes.Length;
            if (n == 0) return;
            bool isJungle = biomeId == BiomeIdV6.OvergrownJungle;

            var queue = new NativeList<int>(n * 2, Allocator.Temp);

            for (int iter = 0; iter < n; iter++)
            {
                // 选取最小熵（合法状态最少）的未坍缩节点
                int bestIdx = -1;
                int bestCount = 99;
                uint bestTie = uint.MaxValue;

                for (int i = 0; i < n; i++)
                {
                    if (nodes[i].State >= 0) continue;
                    int cnt = PopCount5(nodes[i].Domain);
                    if (cnt == 0)
                    {
                        WfcNode fix = nodes[i];
                        fix.Domain = StateBitOpen;
                        fix.State = 4;
                        nodes[i] = fix;
                        continue;
                    }
                    uint tie = TerrainV6Math.Hash(nodes[i].Hash, (uint)iter, townSeed, 0x57464331u);
                    if (cnt < bestCount || (cnt == bestCount && tie < bestTie))
                    {
                        bestCount = cnt;
                        bestTie = tie;
                        bestIdx = i;
                    }
                }

                if (bestIdx < 0) break;

                // 按生态加权确定性坍缩
                WfcNode cur = nodes[bestIdx];
                sbyte chosen = SampleWeightedState(cur.Domain, cur.Hash ^ (uint)(iter * 2654435761u), isJungle);
                cur.State = chosen;
                cur.Domain = (byte)(1 << chosen);
                nodes[bestIdx] = cur;

                // AC-3 局部约束传播
                queue.Clear();
                queue.Add(bestIdx);
                int qHead = 0;
                while (qHead < queue.Length)
                {
                    int srcIdx = queue[qHead++];
                    WfcNode src = nodes[srcIdx];
                    if (src.State < 0) continue;

                    for (int nbIdx = 0; nbIdx < n; nbIdx++)
                    {
                        if (nbIdx == srcIdx || nodes[nbIdx].State >= 0) continue;
                        float dSq = math.distancesq(src.Pos, nodes[nbIdx].Pos);
                        if (dSq > 13.5f * 13.5f) continue;

                        WfcNode nb = nodes[nbIdx];
                        byte oldDom = nb.Domain;
                        byte newDom = oldDom;

                        // 规则 1：两栋大型仓库 Warehouse(1) 禁止在 12.5m 内紧邻堆叠
                        if (src.State == 1 && dSq < 12.5f * 12.5f)
                        {
                            newDom &= unchecked((byte)~StateBitWarehouse);
                        }
                        // 规则 2：路障小件 StreetChoke(3) 禁止在 10.5m 内成对重复
                        if (src.State == 3 && dSq < 10.5f * 10.5f)
                        {
                            newDom &= unchecked((byte)~StateBitChoke);
                        }
                        // 规则 3：同型 CornerShell(0) 若邻域还有其它建筑状态，则避免 9.5m 内连排复制
                        if (src.State == 0 && dSq < 9.5f * 9.5f && (newDom & (StateBitWarehouse | StateBitRubble | StateBitChoke)) != 0)
                        {
                            newDom &= unchecked((byte)~StateBitCorner);
                        }

                        if (newDom == 0) newDom = StateBitOpen;
                        if (newDom != oldDom)
                        {
                            nb.Domain = newDom;
                            nodes[nbIdx] = nb;
                            if (PopCount5(newDom) == 1)
                            {
                                queue.Add(nbIdx);
                            }
                        }
                    }
                }
            }

            queue.Dispose();
        }

        private static void CommitRuinNode(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            in OrganicTownSpec town,
            float townBaseH,
            in WfcNode nd,
            byte variant,
            bool hasViaduct,
            float2 viaSegA,
            float2 viaSegB,
            ref NativeList<CommittedBlock> committed,
            ref NativeList<MacroZoneV6> zoneList,
            ref NativeList<PlannedLandmarkSlot> landmarkList,
            ref int nextSlotId)
        {
            float r = GetVariantFootprintRadius(variant);
            // 严禁任何大楼/厂房穿刺高架铁路桥柱或桥面（最小中心距 >= max(9.5, r + 4.8)m）
            if (hasViaduct)
            {
                float dVia = TerrainV6ContinuousField.DistToSegment2D(nd.Pos.x, nd.Pos.y, viaSegA.x, viaSegA.y, viaSegB.x, viaSegB.y, out _, out _);
                if (dVia < math.max(9.5f, r + 4.8f))
                {
                    return;
                }
            }
            // 适配 2~3 层现代混凝土工业楼（主城略紧凑加密至 4~6 栋错落围合宽街，中心距仍远超 N6 6.0m 下限）
            float sepBase = town.TownId == 1 ? 9.8f : 11.0f;
            float sepPad = town.TownId == 1 ? 1.8f : 2.6f;
            for (int c = 0; c < committed.Length; c++)
            {
                float minSep = math.max(sepBase, r + committed[c].Radius + sepPad);
                if (math.distancesq(nd.Pos, committed[c].Pos) < minSep * minSep)
                {
                    return;
                }
            }

            committed.Add(new CommittedBlock { Pos = nd.Pos, Radius = r });

            // 沿街切线 ±12° 任意连续朝向（带 0°/180° 临街翻转）
            float yawJitter = (((nd.Hash >> 12) & 0xFFu) * (1.0f / 255.0f) * 24.0f) - 12.0f;
            float flip = ((nd.Hash >> 20) & 1u) != 0u ? 180.0f : 0.0f;
            float yawDeg = NormalizeDeg360(nd.StreetYawDeg + yawJitter + flip);
            byte rot90 = (byte)(((int)math.round(yawDeg / 90.0f)) & 3);

            int wx = (int)math.round(nd.Pos.x);
            int wy = (int)math.round(nd.Pos.y);
            GetVariantDims(variant, out int bw, out int bh);
            int padR = (int)math.ceil(r);

            float rawLocalH = TerrainV6ContinuousField.EvaluateRawPlainHeight(in planet, planetSeed, wx, wy);
            float groundY = math.max(0.25f, math.lerp(rawLocalH, townBaseH, 0.72f));

            byte cat = town.Tier == 2 ? LandmarkCategoryV6.RuinBlockLarge
                : (town.Tier == 1 ? LandmarkCategoryV6.RuinBlockMedium : LandmarkCategoryV6.RuinBlockSmall);

            landmarkList.Add(new PlannedLandmarkSlot
            {
                SlotId = nextSlotId++,
                Category = cat,
                BiomeId = town.BiomeId,
                FactionId = 0,
                Rotation90 = rot90,
                OriginX = wx,
                OriginY = wy,
                FootprintW = bw,
                FootprintH = bh,
                FootprintRadius = padR,
                BlendWidth = 4,
                SeedHash = nd.Hash,
                FallbackWhiteboxKind = (byte)(10 + (variant & 3)),
                ParentTownId = (short)town.TownId,
                ArchetypeVariant = variant,
                ElevationTier = TerrainV6Height.TierBase0,
                BiomeOverlayId = town.BiomeId,
                YawDegrees = yawDeg,
                GroundY = groundY,
            });

            // 圆形光滑压平地基（兼容任意 0..360° 建筑朝向，绝不悬空或切穿）
            int outerR = padR + 4;
            zoneList.Add(new MacroZoneV6
            {
                Kind = MacroZoneKind.LandmarkPad,
                BiomeId = town.BiomeId,
                Priority = 78,
                Ax = wx,
                Ay = wy,
                Bx = bw,
                By = bh,
                Radius = padR,
                OuterRadius = outerR,
                MinX = wx - outerR - 32,
                MinY = wy - outerR - 32,
                MaxX = wx + outerR + 32,
                MaxY = wy + outerR + 32,
                SubSeed = nd.Hash,
                TargetHeight = groundY,
            });
        }

        private static void EmitRoadSegZone(ref NativeList<MacroZoneV6> zoneList, float2 a, float2 b, int halfW, byte biomeId, uint seed)
        {
            int ax = (int)math.round(a.x);
            int ay = (int)math.round(a.y);
            int bx = (int)math.round(b.x);
            int by = (int)math.round(b.y);
            int pad = halfW + 18;
            zoneList.Add(new MacroZoneV6
            {
                Kind = MacroZoneKind.RoadCorridor,
                BiomeId = biomeId,
                Priority = 85,
                Ax = ax,
                Ay = ay,
                Bx = bx,
                By = by,
                Radius = halfW,
                MinX = math.min(ax, bx) - pad,
                MinY = math.min(ay, by) - pad,
                MaxX = math.max(ax, bx) + pad,
                MaxY = math.max(ay, by) + pad,
                SubSeed = seed,
            });
        }

        private static float2 EvalCatmullRomChain(NativeArray<float2> pts, float t01)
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

        private static float FindNearestStreetYaw(float2 pos, in NativeList<StreetSeg> segs, float fallbackDeg)
        {
            float bestD = 1e9f;
            float bestYaw = fallbackDeg;
            for (int i = 0; i < segs.Length; i++)
            {
                float d = TerrainV6ContinuousField.DistToSegment2D(pos.x, pos.y, segs[i].A.x, segs[i].A.y, segs[i].B.x, segs[i].B.y, out _, out float2 tan);
                if (d < bestD)
                {
                    bestD = d;
                    bestYaw = NormalizeDeg360(math.degrees(math.atan2(tan.x, tan.y)));
                }
            }
            return bestYaw;
        }

        private static sbyte SampleWeightedState(byte domain, uint hash, bool isJungle)
        {
            int w0 = (domain & StateBitCorner) != 0 ? 30 : 0;
            int w1 = (domain & StateBitWarehouse) != 0 ? 24 : 0;
            int w2 = (domain & StateBitRubble) != 0 ? (isJungle ? 30 : 24) : 0;
            int w3 = (domain & StateBitChoke) != 0 ? 18 : 0;
            int w4 = (domain & StateBitOpen) != 0 ? (isJungle ? 34 : 20) : 0;
            int total = w0 + w1 + w2 + w3 + w4;
            if (total <= 0) return 4;

            int pick = (int)(hash % (uint)total);
            if (pick < w0) return 0; pick -= w0;
            if (pick < w1) return 1; pick -= w1;
            if (pick < w2) return 2; pick -= w2;
            if (pick < w3) return 3;
            return 4;
        }

        private static byte PickFirstValidVariant(byte domain, uint hash)
        {
            int start = (int)(hash & 3u);
            for (int k = 0; k < 4; k++)
            {
                byte v = (byte)((start + k) & 3);
                if ((domain & (1 << v)) != 0) return v;
            }
            return 255;
        }

        private static int PopCount5(byte m)
        {
            int c = 0;
            for (int b = 0; b < 5; b++) if ((m & (1 << b)) != 0) c++;
            return c;
        }

        private static float GetVariantFootprintRadius(byte variant)
        {
            switch (variant & 3)
            {
                case 0: return 5.2f; // corner_shell_a (10x10)
                case 1: return 5.8f; // warehouse_shell (11x8)
                case 2: return 4.2f; // yard_rubble (8x8)
                default: return 3.5f; // street_choke (6x5)
            }
        }

        private static void GetVariantDims(byte variant, out int w, out int h)
        {
            switch (variant & 3)
            {
                case 0: w = 10; h = 10; break;
                case 1: w = 11; h = 8; break;
                case 2: w = 8; h = 8; break;
                default: w = 6; h = 5; break;
            }
        }

        private static float NormalizeDeg360(float deg)
        {
            deg %= 360.0f;
            if (deg < 0f) deg += 360.0f;
            return deg;
        }
    }
}
