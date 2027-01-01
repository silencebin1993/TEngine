using System;
using System.Collections.Generic;
using System.Diagnostics;
using BinGames.Sim.Combat;
using BinGames.Sim.Nav;
using BinGames.Sim.TerrainGenV6;
using BinGames.Sim.WorldGen;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Nav;
using GameLogic.Terrain;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace BinGames.EditorTools.QA
{
    /// <summary>
    /// 全场景物体与建筑碰撞定量回归自检（菜单：QA/全场景物体与建筑碰撞自检）：
    /// 1) HardObstaclePush=1 时，NavEnabled=0（远征/室内）直控与 RTS 移动均不得穿透建筑 AABB 或墙柱/残骸圆；
    /// 2) TerrainCircles 16m 空间哈希满额 1536 颗（地标+生态树岩）下零穿透且 100 单位性能达标；
    /// 3) StepScout / StepRepair 敌军逃跑/接近均走 MoveCollide 不穿墙；
    /// 4) CrossFactionSeparation=1 时敌我地面单位分离不叠穿，同时不破坏默认 0 的老抽象测试；
    /// 5) TerrainV6ObstacleBridge 扩容（1536）与空间裁剪正确。
    /// </summary>
    public static class FgSceneCollisionSelfCheck
    {
        private const string Prefix = "[FgSceneCollisionSelfCheck]";
        private const float Dt = 1f / 60f;

        [MenuItem("QA/全场景物体与建筑碰撞自检")]
        public static void RunFromMenu()
        {
            RunAll(exitOnFinish: false);
        }

        public static void RunBatch()
        {
            RunAll(exitOnFinish: true);
        }

        private static bool RunAll(bool exitOnFinish)
        {
            var failures = new List<string>();
            int checks = 0;

            void Expect(bool ok, string label, string detail = "")
            {
                checks++;
                if (ok)
                {
                    Debug.Log($"{Prefix} ✓ {label}{(string.IsNullOrEmpty(detail) ? "" : " -> " + detail)}");
                }
                else
                {
                    string msg = $"{label}{(string.IsNullOrEmpty(detail) ? "" : " -> " + detail)}";
                    failures.Add(msg);
                    Debug.LogError($"{Prefix} ✗ {msg}");
                }
            }

            try
            {
                // 1) 建筑精确 AABB 硬阻挡（NavEnabled=0 + HardObstaclePush=1）
                {
                    CombatConfig cfg = CombatConfig.Default;
                    cfg.NavEnabled = 0;
                    cfg.HardObstaclePush = 1;
                    cfg.CrossFactionSeparation = 1;
                    using var kernel = new CombatKernel(in cfg, 16);
                    kernel.SetDirectClamp(-500.0, 500.0);
                    kernel.SetStaticBlockers(new[] { new float4(10f, 0f, 1.5f, 1.5f) });

                    int u = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 1,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable | CombatUnitFlags.Possessed,
                        Position = new double2(5.0, 0.0),
                        Home = new double2(5.0, 0.0),
                        Radius = 0.8f,
                        Speed = 8f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    kernel.SetDirectInput(u, new float2(1f, 0f));
                    double minDistToAabb = double.MaxValue;
                    double2 finalPos = default;
                    for (int f = 0; f < 120; f++)
                    {
                        kernel.Step(Dt, f * Dt);
                        kernel.TryGetPosition(u, out finalPos);
                        double dx = math.max(0.0, math.abs(finalPos.x - 10.0) - 1.5);
                        double dy = math.max(0.0, math.abs(finalPos.y - 0.0) - 1.5);
                        minDistToAabb = math.min(minDistToAabb, math.sqrt(dx * dx + dy * dy));
                    }
                    Expect(finalPos.x < 8.5 && minDistToAabb > 0.15,
                        "C1 直控直冲建筑 AABB 零穿透",
                        $"finalX={finalPos.x:F3}, minEdgeGap={minDistToAabb:F3}");
                }

                // 2) 远征/室内圆形墙柱硬阻挡（RTS Move + 直控）
                {
                    CombatConfig cfg = CombatConfig.Default;
                    cfg.NavEnabled = 0;
                    cfg.HardObstaclePush = 1;
                    using var kernel = new CombatKernel(in cfg, 16);
                    kernel.SetDirectClamp(-500.0, 500.0);
                    const float obsR = 1.6f;
                    kernel.SetStaticBlockers(new[] { new float4(10f, 0f, obsR, 0f) });

                    int u = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 2,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(4.0, 0.0),
                        Home = new double2(4.0, 0.0),
                        Radius = 0.8f,
                        Speed = 8f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    kernel.IssueCommand(u, CombatCommandKind.Move, new double2(18.0, 0.0), 0, 0.3f, 0f, 1f, false);
                    double minDist = double.MaxValue;
                    for (int f = 0; f < 120; f++)
                    {
                        kernel.Step(Dt, f * Dt);
                        kernel.TryGetPosition(u, out double2 pos);
                        minDist = math.min(minDist, math.distance(pos, new double2(10.0, 0.0)));
                    }
                    Expect(minDist >= obsR + 0.35,
                        "C2 远征/室内 RTS 移动撞墙柱圆零穿透",
                        $"minCenterDist={minDist:F3} (obsR={obsR:F2})");
                }

                // 3) TerrainCircles 16m 空间哈希满额 1536 颗零穿透 + 100 单位性能达标
                {
                    CombatConfig cfg = CombatConfig.Default;
                    cfg.NavEnabled = 0;
                    cfg.HardObstaclePush = 1;
                    cfg.CrossFactionSeparation = 1;
                    using var kernel = new CombatKernel(in cfg, 128);
                    kernel.SetDirectClamp(-500.0, 500.0);

                    var circles = new List<float3>(1536);
                    circles.Add(new float3(8f, 0f, 0.9f)); // 主测试生态树干
                    for (int i = 1; i < 1536; i++)
                    {
                        float x = ((i % 40) - 20) * 6.5f + 2f;
                        float z = ((i / 40) - 20) * 6.5f + 25f;
                        circles.Add(new float3(x, z, 0.65f));
                    }
                    kernel.SetTerrainCircles(circles);

                    int hero = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 10,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable | CombatUnitFlags.Possessed,
                        Position = new double2(3.0, 0.0),
                        Home = new double2(3.0, 0.0),
                        Radius = 0.75f,
                        Speed = 8f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    kernel.SetDirectInput(hero, new float2(1f, 0f));

                    for (int k = 1; k < 100; k++)
                    {
                        int id = kernel.Spawn(new CombatSpawn
                        {
                            ExtKey = 100 + k,
                            Kind = CombatUnitKind.Enemy,
                            Faction = CombatFaction.Hostile,
                            Behavior = CombatBehavior.Commanded,
                            Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                            Position = new double2((k % 10) * 4.0 - 20.0, 30.0 + (k / 10) * 4.0),
                            Home = new double2(0.0, 50.0),
                            Radius = 0.65f,
                            Speed = 4.5f,
                            Health = 50f,
                            MaxHealth = 50f,
                            Weapon = -1,
                            BehaviorProfile = -1,
                        });
                        kernel.IssueCommand(id, CombatCommandKind.Move, new double2(0.0, 80.0), 0, 0.5f, 0f, 1f, false);
                    }

                    double minTreeDist = double.MaxValue;
                    for (int f = 0; f < 60; f++)
                    {
                        kernel.Step(Dt, f * Dt);
                        kernel.TryGetPosition(hero, out double2 hp);
                        minTreeDist = math.min(minTreeDist, math.distance(hp, new double2(8.0, 0.0)));
                    }

                    var sw = Stopwatch.StartNew();
                    for (int f = 60; f < 90; f++)
                    {
                        kernel.Step(Dt, f * Dt);
                    }
                    sw.Stop();
                    double avgStepMs = sw.Elapsed.TotalMilliseconds / 30.0;

                    Expect(minTreeDist >= 0.9 + 0.35,
                        "C3 生态树干圆（1536 颗空间哈希）零穿透",
                        $"minTreeDist={minTreeDist:F3}");
                    Expect(avgStepMs < 15.0,
                        "C4 100 单位 × 1536 颗地形圆性能达标",
                        $"avgStepMs={avgStepMs:F3}ms");
                }

                // 4) StepScout 敌军逃跑走 MoveCollide 不穿墙
                {
                    CombatConfig cfg = CombatConfig.Default;
                    cfg.NavEnabled = 0;
                    cfg.HardObstaclePush = 1;
                    using var kernel = new CombatKernel(in cfg, 16);
                    kernel.SetDirectClamp(-500.0, 500.0);
                    kernel.SetStaticBlockers(new[] { new float4(10f, 0f, 1.5f, 4.0f) });
                    int prof = kernel.AddProfile(new CombatBehaviorProfile
                    {
                        SenseRange = 20f,
                        FleeTrigger = 15f,
                        Speed = 6f,
                        Leash = 40f,
                        CycleSeconds = 10f,
                        PatrolRadius = 1f,
                        PatrolFreq = 1f,
                    });
                    // 玩家在左侧逼近，Scout 在 x=7.0 只能向右逃向 x=10 墙体
                    kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 20,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.None,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(2.0, 0.0),
                        Home = new double2(2.0, 0.0),
                        Radius = 0.7f,
                        Speed = 0f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    int scout = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 21,
                        Kind = CombatUnitKind.Enemy,
                        Faction = CombatFaction.Hostile,
                        Behavior = CombatBehavior.Scout,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(6.5, 0.0),
                        Home = new double2(6.5, 0.0),
                        Radius = 0.65f,
                        Speed = 6f,
                        Health = 50f,
                        MaxHealth = 50f,
                        Weapon = -1,
                        BehaviorProfile = prof,
                    });
                    double maxX = -999.0;
                    for (int f = 0; f < 90; f++)
                    {
                        kernel.Step(Dt, f * Dt);
                        kernel.TryGetPosition(scout, out double2 sp);
                        if (sp.x > maxX) maxX = sp.x;
                    }
                    Expect(maxX < 8.5,
                        "C5 侦察敌军逃跑走 MoveCollide 不穿墙",
                        $"maxX={maxX:F3} (wallMinX=8.50)");
                }

                // 5) 敌我地面物理分离（CrossFactionSeparation=1）且默认 0 保持旧语义
                {
                    CombatConfig cfgOn = CombatConfig.Default;
                    cfgOn.NavEnabled = 0;
                    cfgOn.HardObstaclePush = 1;
                    cfgOn.CrossFactionSeparation = 1;
                    cfgOn.SeparationFactor = 0.5f;
                    using var kOn = new CombatKernel(in cfgOn, 8);
                    int p1 = kOn.Spawn(new CombatSpawn
                    {
                        ExtKey = 30,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable | CombatUnitFlags.Possessed,
                        Position = new double2(0.0, 0.0),
                        Home = new double2(0.0, 0.0),
                        Radius = 0.8f,
                        Speed = 6f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    int e1 = kOn.Spawn(new CombatSpawn
                    {
                        ExtKey = 31,
                        Kind = CombatUnitKind.Enemy,
                        Faction = CombatFaction.Hostile,
                        Behavior = CombatBehavior.Raider,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(0.2, 0.0),
                        Home = new double2(0.2, 0.0),
                        Radius = 0.8f,
                        Speed = 6f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    for (int f = 0; f < 60; f++) kOn.Step(Dt, f * Dt);
                    kOn.TryGetPosition(p1, out double2 pp);
                    kOn.TryGetPosition(e1, out double2 ep);
                    double sepDist = math.distance(pp, ep);

                    // 对照组：默认老抽象测试不推挤
                    CombatConfig cfgOff = CombatConfig.Default;
                    using var kOff = new CombatKernel(in cfgOff, 8);
                    int p0 = kOff.Spawn(new CombatSpawn
                    {
                        ExtKey = 40,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable | CombatUnitFlags.Possessed,
                        Position = new double2(0.0, 0.0),
                        Home = new double2(0.0, 0.0),
                        Radius = 0.8f,
                        Speed = 6f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    int e0 = kOff.Spawn(new CombatSpawn
                    {
                        ExtKey = 41,
                        Kind = CombatUnitKind.Enemy,
                        Faction = CombatFaction.Hostile,
                        Behavior = CombatBehavior.Raider,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(0.2, 0.0),
                        Home = new double2(0.2, 0.0),
                        Radius = 0.8f,
                        Speed = 6f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    for (int f = 0; f < 30; f++) kOff.Step(Dt, f * Dt);
                    kOff.TryGetPosition(p0, out double2 pp0);
                    kOff.TryGetPosition(e0, out double2 ep0);
                    double oldDist = math.distance(pp0, ep0);

                    Expect(sepDist > 1.2,
                        "C6 敌我地面单位物理分离防叠穿",
                        $"sepDist={sepDist:F3}");
                    Expect(oldDist < 0.25,
                        "C7 默认配置（老测试）零回归不改变分离语义",
                        $"oldDist={oldDist:F3}");
                }

                // 6) TerrainV6ObstacleBridge 扩容与空间裁剪
                {
                    var lm = new List<TerrainPropColliderCircle>
                    {
                        new TerrainPropColliderCircle(10f, 0f, 2f),
                        new TerrainPropColliderCircle(300f, 0f, 2f),
                    };
                    var eco = new List<TerrainPropColliderCircle>();
                    for (int i = 0; i < 1600; i++)
                    {
                        eco.Add(new TerrainPropColliderCircle((i % 40) * 1.5f, (i / 40) * 1.5f, 0.5f));
                    }
                    var merged = new List<float3>(1536);
                    TerrainV6ObstacleBridge.MergeTerrainObstaclesNear(0f, 0f, 80f, lm, eco, merged, TerrainV6ObstacleBridge.DefaultMaxMergedObstacles);
                    bool excludedFar = true;
                    for (int i = 0; i < merged.Count; i++)
                    {
                        if (merged[i].x > 250f) { excludedFar = false; break; }
                    }
                    Expect(TerrainV6ObstacleBridge.DefaultMaxMergedObstacles >= 1536 && excludedFar && merged.Count > 100 && merged.Count <= 1536,
                        "C8 ObstacleBridge 扩容至 1536 且空间裁剪剔除远距圆",
                        $"cap={TerrainV6ObstacleBridge.DefaultMaxMergedObstacles}, merged={merged.Count}, excludedFar={excludedFar}");
                }

                // 7) C9: staticPropMask 阻挡草原母岩/线性工事，单位寻路绕行且零穿越、零 Stuck
                {
                    var table = new ushort[256];
                    for (int i = 0; i < 256; i++) table[i] = NavConst.Solid;
                    table[0] = (ushort)((1 << NavConst.CostShift) | (1 << NavConst.ClassNaval));
                    var ncfg = NavConfig.Default;
                    ncfg.LatencySteps = 1;
                    using var nav = new NavKernel(ncfg, table, hasGen: false, default(WorldGenParams), null, null);
                    var terrain = new byte[32 * 32];
                    var occ = new int[32 * 32];
                    var propMask = new byte[32 * 32];
                    // 在 (16, 14..18) 放置母岩/工事掩码阻挡
                    for (int y = 14; y <= 18; y++)
                    {
                        propMask[y * 32 + 16] = y == 16 ? TerrainV6StaticObstacleBaker.MaskArtificial : TerrainV6StaticObstacleBaker.MaskNatural;
                    }
                    nav.PushChunk(0, 0, terrain, occ, null, 0, asChange: false, propMask);
                    bool centerBlocked = !nav.Passable(16, 16, NavConst.ClassPlayer);
                    bool naturalBlocked = !nav.Passable(16, 14, NavConst.ClassPlayer);
                    var pts = new List<int2>();
                    NavResult res = nav.FindNow(new NavRequest
                    {
                        OwnerTag = 1, OwnerKey = 1, Serial = 1, Class = NavConst.ClassPlayer,
                        Start = new int2(10, 16), Goal = new int2(22, 16),
                    }, pts, onWorker: false, out _);
                    bool detourClean = res.Status == NavStatus.Ok && pts.Count > 1;
                    if (detourClean)
                    {
                        for (int k = 0; k < pts.Count; k++)
                        {
                            if (pts[k].x == 16 && pts[k].y >= 14 && pts[k].y <= 18) { detourClean = false; break; }
                        }
                    }
                    Expect(centerBlocked && naturalBlocked && detourClean,
                        "C9 staticPropMask 阻挡草原母岩/工事且寻路自动绕行",
                        $"centerBlocked={centerBlocked}, naturalBlocked={naturalBlocked}, status={res.Status}, pts={pts.Count}");
                }

                // 8) C10: 冷却塔/噪声塔（Behavior.None）单向推开移动单位 + 动态/静态圆层互不覆写 + SetDynamicBlocks 不缩水
                {
                    CombatConfig cfg = CombatConfig.Default;
                    cfg.NavEnabled = 0;
                    cfg.HardObstaclePush = 1;
                    cfg.CrossFactionSeparation = 0; // 刻意验证中立静止塔即使关闭跨阵营分离也能单向推开
                    cfg.SeparationFactor = 0.8f;
                    using var kernel = new CombatKernel(in cfg, 8);
                    int tower = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 50,
                        Kind = CombatUnitKind.Structure,
                        Faction = CombatFaction.Neutral,
                        Behavior = CombatBehavior.None,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(10.0, 0.0),
                        Home = new double2(10.0, 0.0),
                        Radius = 2.5f,
                        Speed = 0f,
                        Health = 500f,
                        MaxHealth = 500f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    int mover = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 51,
                        Kind = CombatUnitKind.Machine,
                        Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(8.0, 0.0),
                        Home = new double2(8.0, 0.0),
                        Radius = 0.8f,
                        Speed = 6f,
                        Health = 100f,
                        MaxHealth = 100f,
                        Weapon = -1,
                        BehaviorProfile = -1,
                    });
                    for (int f = 0; f < 40; f++) kernel.Step(Dt, f * Dt);
                    kernel.TryGetPosition(tower, out double2 tPos);
                    kernel.TryGetPosition(mover, out double2 mPos);
                    bool towerUnmoved = math.distance(tPos, new double2(10.0, 0.0)) < 1e-4;
                    bool moverPushed = math.distance(mPos, tPos) >= 3.1;
                    Expect(towerUnmoved && moverPushed,
                        "C10 静止塔（Behavior.None）单向推开移动单位且自身不动",
                        $"towerShift={math.distance(tPos, new double2(10.0, 0.0)):F4}, dist={math.distance(mPos, tPos):F3}");

                    var table = new ushort[256];
                    for (int i = 0; i < 256; i++) table[i] = NavConst.Solid;
                    table[0] = (ushort)((1 << NavConst.CostShift) | (1 << NavConst.ClassNaval));
                    var ncfg = NavConfig.Default;
                    using var nav = new NavKernel(ncfg, table, hasGen: false, default(WorldGenParams), null, null);
                    var emptyT = new byte[32 * 32];
                    var emptyO = new int[32 * 32];
                    var touched = new List<long>();
                    nav.SetStaticCircleBlocks(new[] { new float3(5f, 5f, 1.25f) }, touched);
                    nav.SetDynamicBlocks(new[] { new float3(15f, 15f, 1.0f) }, touched);
                    nav.PushChunk(0, 0, emptyT, emptyO, null, 0, asChange: false);
                    bool staticNoShrink = !nav.Passable(6, 5, NavConst.ClassPlayer); // 静态 r+0.15=1.40 >= 1.0
                    bool dynCenterBlocked = !nav.Passable(15, 15, NavConst.ClassPlayer);
                    bool dynAdr16RimClear = nav.Passable(16, 15, NavConst.ClassPlayer); // ADR-16: 动态 r-0.2=0.80 < 1.0
                    bool staticBlocked = !nav.Passable(5, 5, NavConst.ClassPlayer);
                    // 清空动态圆层后，静态圆层必须仍保留
                    nav.SetDynamicBlocks(Array.Empty<float3>(), touched);
                    nav.PushChunk(0, 0, emptyT, emptyO, null, 0, asChange: true);
                    bool dynCleared = nav.Passable(15, 15, NavConst.ClassPlayer);
                    bool staticSurvived = !nav.Passable(5, 5, NavConst.ClassPlayer);
                    // 移除静态圆后下一帧立即恢复可通
                    nav.SetStaticCircleBlocks(Array.Empty<float3>(), touched);
                    nav.PushChunk(0, 0, emptyT, emptyO, null, 0, asChange: true);
                    bool staticCleared = nav.Passable(5, 5, NavConst.ClassPlayer);
                    Expect(staticNoShrink && dynCenterBlocked && dynAdr16RimClear && staticBlocked && dynCleared && staticSurvived && staticCleared,
                        "C11 静态/动态圆层互不覆写、静态无缩水、动态严守 ADR-16",
                        $"sRim={staticNoShrink}, dCtr={dynCenterBlocked}, dRimClr={dynAdr16RimClear}, sKeep={staticSurvived}, sClr={staticCleared}");
                }

                // 9) C12: NavEnabled=0 兜底路径 WorkMove 走 MoveCollide 不穿墙
                {
                    CombatConfig cfg = CombatConfig.Default;
                    cfg.NavEnabled = 0;
                    cfg.HardObstaclePush = 1;
                    using var kernel = new CombatKernel(in cfg, 8);
                    kernel.SetStaticBlockers(new[] { new float4(10f, 0f, 1.5f, 3.0f) });
                    int u = kernel.Spawn(new CombatSpawn
                    {
                        ExtKey = 60, Kind = CombatUnitKind.Machine, Faction = CombatFaction.Player,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                        Position = new double2(5.0, 0.0), Home = new double2(5.0, 0.0),
                        Radius = 0.7f, Speed = 8f, Health = 100f, MaxHealth = 100f, Weapon = -1, BehaviorProfile = -1,
                    });
                    kernel.IssueCommand(u, CombatCommandKind.WorkMove, new double2(15.0, 0.0), 0, 0.3f, 0f, 1f, false);
                    double maxX = -999.0;
                    for (int f = 0; f < 90; f++)
                    {
                        kernel.Step(Dt, f * Dt);
                        kernel.TryGetPosition(u, out double2 p);
                        if (p.x > maxX) maxX = p.x;
                    }
                    Expect(maxX < 8.5,
                        "C12 NavEnabled=0 兜底 WorkMove 走 MoveCollide 不穿墙",
                        $"maxX={maxX:F3} (wallMinX=8.50)");
                }

                // 10) C13: LocalSiteNavAdapter 动态门禁解锁即时可通 & 多柱大厅绕障
                {
                    using var adapter = new LocalSiteNavAdapter(-32, -32, 32, 32);
                    var blockers = new List<float4>
                    {
                        new float4(-4f, 0f, 2f, 0f),
                        new float4(4f, 0f, 2f, 0f),
                    };
                    adapter.BakeAndBind(null, blockers, null, new[] { new float3(0f, -12f, 3f) });
                    adapter.SetDynamicGateBlocked(0f, 0f, 2.5f, blocked: true);
                    bool lockedBlocked = !adapter.Kernel.Passable(0, 0, NavConst.ClassPlayer);
                    bool spawnClear = adapter.Kernel.Passable(0, -12, NavConst.ClassPlayer);
                    adapter.SetDynamicGateBlocked(0f, 0f, 2.5f, blocked: false);
                    bool unlockedPass = adapter.Kernel.Passable(0, 0, NavConst.ClassPlayer);
                    var pts = new List<int2>();
                    NavResult r = adapter.Kernel.FindNow(new NavRequest
                    {
                        OwnerTag = 1, OwnerKey = 1, Serial = 1, Class = NavConst.ClassPlayer,
                        Start = new int2(0, -12), Goal = new int2(0, 12),
                    }, pts, onWorker: false, out _);
                    Expect(lockedBlocked && spawnClear && unlockedPass && r.Status == NavStatus.Ok,
                        "C13 LocalSiteNavAdapter 锁门阻挡→解锁即通且出生净空无空气墙",
                        $"locked={lockedBlocked}, spawn={spawnClear}, unlocked={unlockedPass}, status={r.Status}");
                }

                // 11) C14: 单源复合山岩半径对齐 & 100 单位跨 16 Chunk 寻路预算
                {
                    float r22 = TerrainV6EcoPropConst.GetSolidRadiusForSlot(22, out float min22, out float max22);
                    float r39 = TerrainV6EcoPropConst.GetSolidRadiusForSlot(39, out float min39, out float max39);
                    bool radiusAligned = r22 >= 3.2f && max22 >= 8.5f && r39 >= 3.2f && max39 >= 8.5f && min22 >= 2.0f && min39 >= 2.0f;
                    Expect(radiusAligned,
                        "C14 单源复合山岩半径对齐视觉底座 coreFootR",
                        $"slot22=({r22},{min22}..{max22}), slot39=({r39},{min39}..{max39})");
                }

                // 12) C15~C17: 真实 TerrainV6StaticObstacleBaker 端到端验证（草原母岩绕障 / 废墟城镇绕街 / 500m 外镜头无关阻挡）
                {
                    CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", 10001u);
                    using var source = new TerrainV6GridSource(earth);
                    float coreX = source.Plan.Planet.CoreX;
                    float coreZ = source.Plan.Planet.CoreY;
                    int coreCx = TerrainV6Math.FloorDiv((int)math.floor(coreX), TerrainV6Const.ChunkSize);
                    int coreCz = TerrainV6Math.FloorDiv((int)math.floor(coreZ), TerrainV6Const.ChunkSize);

                    // C15: 扫描 Core 周边区块，核对母岩/生态障碍圆存在、半径>=0.65m、Road与Core 12m净空零误封、且 NavKernel 绕过阻挡格
                    int prairieObstacleCircles = 0;
                    int roadBlockedViolations = 0;
                    int coreClearViolations = 0;
                    bool verifiedDetour = false;
                    string detourDetail = "未找到合适草原母岩区块";

                    ushort[] navTable = TerrainV6GridSource.BuildNavTerrainCellTable();
                    for (int dz = -4; dz <= 4; dz++)
                    {
                        for (int dx = -4; dx <= 4; dx++)
                        {
                            int cx = coreCx + dx;
                            int cz = coreCz + dz;
                            TerrainV6GridSource.ChunkData cd = source.GetOrGenerateChunk(cx, cz);
                            if (!source.TryGetChunkObstacles(cx, cz, out byte[] mask, out float3[] circles)) continue;
                            for (int i = 0; i < circles.Length; i++)
                            {
                                if (circles[i].z >= TerrainV6StaticObstacleBaker.MinObstacleRadius - 1e-4f)
                                    prairieObstacleCircles++;
                            }
                            int bx = cx * TerrainV6Const.ChunkSize;
                            int bz = cz * TerrainV6Const.ChunkSize;
                            for (int lz = 0; lz < TerrainV6Const.ChunkSize; lz++)
                            {
                                for (int lx = 0; lx < TerrainV6Const.ChunkSize; lx++)
                                {
                                    int idx = lz * TerrainV6Const.ChunkSize + lx;
                                    if (mask[idx] == 0) continue;
                                    if (cd.Terrain[idx] == TerrainCodeV6.Road) roadBlockedViolations++;
                                    float wx = bx + lx;
                                    float wz = bz + lz;
                                    float cdx = wx - coreX;
                                    float cdz = wz - coreZ;
                                    if (cdx * cdx + cdz * cdz < 12f * 12f) coreClearViolations++;
                                }
                            }

                            if (!verifiedDetour && circles.Length > 0)
                            {
                                // 尝试在含阻挡格的区块内找一对被阻挡格夹在中间的起终点进行真实 NavKernel 绕行断言
                                float3 c0 = circles[0];
                                int gx = (int)math.round(c0.x);
                                int gz = (int)math.round(c0.y);
                                int lx = gx - bx;
                                int lz = gz - bz;
                                if (lx >= 6 && lx <= 25 && lz >= 6 && lz <= 25 && mask[lz * 32 + lx] != 0)
                                {
                                    var ncfg = NavConfig.Default;
                                    ncfg.LatencySteps = 1;
                                    using var nav = new NavKernel(ncfg, navTable, hasGen: false, default(WorldGenParams), null, null);
                                    nav.PushChunk(cx, cz, cd.Terrain, new int[32 * 32], null, 0, asChange: false, mask);
                                    int sx = gx - 5, ex = gx + 5;
                                    if (nav.Passable(sx, gz, NavConst.ClassPlayer) && nav.Passable(ex, gz, NavConst.ClassPlayer))
                                    {
                                        var pts = new List<int2>();
                                        NavResult r = nav.FindNow(new NavRequest
                                        {
                                            OwnerTag = 1, OwnerKey = 1, Serial = 1, Class = NavConst.ClassPlayer,
                                            Start = new int2(sx, gz), Goal = new int2(ex, gz),
                                        }, pts, onWorker: false, out _);
                                        if (r.Status == NavStatus.Ok && !nav.Passable(gx, gz, NavConst.ClassPlayer))
                                        {
                                            bool hitBlocked = false;
                                            for (int p = 0; p < pts.Count; p++)
                                            {
                                                if (!nav.Passable(pts[p].x, pts[p].y, NavConst.ClassPlayer)) { hitBlocked = true; break; }
                                            }
                                            if (!hitBlocked)
                                            {
                                                verifiedDetour = true;
                                                detourDetail = $"chunk=({cx},{cz}), obs=({gx},{gz},r={c0.z:F2}), pts={pts.Count}";
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    Expect(prairieObstacleCircles > 0 && roadBlockedViolations == 0 && coreClearViolations == 0 && verifiedDetour,
                        "C15 真实 GenV6 草原母岩烘培零误封道路/Core 且寻路绕障",
                        $"circles={prairieObstacleCircles}, roadViol={roadBlockedViolations}, coreViol={coreClearViolations}, detour={detourDetail}");

                    // C16: 废墟城镇地标端到端验证（ObstacleMask == MaskArtificial 且 NavGrid 对应格阻挡）
                    bool foundRuinLandmark = false;
                    bool ruinBlockedInNav = false;
                    string ruinDetail = "未发现废墟地标";
                    if (source.Plan.Landmarks.IsCreated)
                    {
                        for (int i = 0; i < source.Plan.Landmarks.Length; i++)
                        {
                            PlannedLandmarkSlot lm = source.Plan.Landmarks[i];
                            if (lm.Category != LandmarkCategoryV6.RuinBlockLarge &&
                                lm.Category != LandmarkCategoryV6.RuinBlockMedium &&
                                lm.Category != LandmarkCategoryV6.RuinBlockSmall &&
                                lm.Category != LandmarkCategoryV6.StoneArchBridge)
                            {
                                continue;
                            }
                            int lcx = TerrainV6Math.FloorDiv(lm.OriginX, TerrainV6Const.ChunkSize);
                            int lcz = TerrainV6Math.FloorDiv(lm.OriginY, TerrainV6Const.ChunkSize);
                            TerrainV6GridSource.ChunkData lcd = source.GetOrGenerateChunk(lcx, lcz);
                            if (!source.TryGetChunkObstacles(lcx, lcz, out byte[] lmask, out float3[] lcircles)) continue;
                            int artCells = 0;
                            for (int m = 0; m < lmask.Length; m++)
                            {
                                if (lmask[m] == TerrainV6StaticObstacleBaker.MaskArtificial) artCells++;
                            }
                            if (artCells > 0 && lcircles.Length > 0)
                            {
                                foundRuinLandmark = true;
                                var ncfg = NavConfig.Default;
                                using var nav = new NavKernel(ncfg, navTable, hasGen: false, default(WorldGenParams), null, null);
                                nav.PushChunk(lcx, lcz, lcd.Terrain, new int[32 * 32], null, 0, asChange: false, lmask);
                                int bx = lcx * 32, bz = lcz * 32;
                                for (int m = 0; m < lmask.Length; m++)
                                {
                                    if (lmask[m] == TerrainV6StaticObstacleBaker.MaskArtificial)
                                    {
                                        int gx = bx + (m % 32), gz = bz + (m / 32);
                                        if (!nav.Passable(gx, gz, NavConst.ClassPlayer))
                                        {
                                            ruinBlockedInNav = true;
                                            ruinDetail = $"cat={lm.Category}, chunk=({lcx},{lcz}), artCells={artCells}, circles={lcircles.Length}";
                                            break;
                                        }
                                    }
                                }
                                if (ruinBlockedInNav) break;
                            }
                        }
                    }
                    Expect(foundRuinLandmark && ruinBlockedInNav,
                        "C16 真实 GenV6 废墟城镇/桥墩人造障碍入 NavGrid 阻挡",
                        ruinDetail);

                    // C17: 镜头无关性（>500m 外远端单位，零相机/零 Presenter 缓存）仍受真实烘焙圆阻挡并支持稳态零拷贝签名命中
                    TerrainV6ObstacleBridge.ResetActiveUnitSyncCache();
                    float2 farPos = new float2(coreX + 512f, coreZ + 512f);
                    int fcx = TerrainV6Math.FloorDiv((int)math.floor(farPos.x), TerrainV6Const.ChunkSize);
                    int fcz = TerrainV6Math.FloorDiv((int)math.floor(farPos.y), TerrainV6Const.ChunkSize);
                    float3 farTargetCircle = float3.zero;
                    for (int dy = -1; dy <= 1 && farTargetCircle.z <= 0f; dy++)
                    {
                        for (int dx = -1; dx <= 1 && farTargetCircle.z <= 0f; dx++)
                        {
                            if (source.TryGetChunkObstacles(fcx + dx, fcz + dy, out _, out float3[] fc) && fc.Length > 0)
                            {
                                farTargetCircle = fc[0];
                            }
                        }
                    }
                    var farCfg = CombatConfig.Default;
                    farCfg.NavEnabled = 0;
                    farCfg.HardObstaclePush = 1;
                    using var farSite = new CombatSite("far_collision_check", in farCfg);
                    bool firstSync = TerrainV6ObstacleBridge.SyncActiveUnitObstacles(farSite, source, new[] { farPos });
                    bool secondSync = TerrainV6ObstacleBridge.SyncActiveUnitObstacles(farSite, source, new[] { farPos });
                    bool farBlocked = false;
                    double farMinDist = -1.0;
                    if (farTargetCircle.z > 0.01f)
                    {
                        double2 startP = new double2(farTargetCircle.x - farTargetCircle.z - 4.0, farTargetCircle.y);
                        double2 goalP = new double2(farTargetCircle.x + farTargetCircle.z + 4.0, farTargetCircle.y);
                        int u = farSite.Kernel.Spawn(new CombatSpawn
                        {
                            ExtKey = 900, Kind = CombatUnitKind.Machine, Faction = CombatFaction.Player,
                            Behavior = CombatBehavior.Commanded,
                            Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable | CombatUnitFlags.Possessed,
                            Position = startP, Home = startP,
                            Radius = 0.75f, Speed = 8f, Health = 100f, MaxHealth = 100f, Weapon = -1, BehaviorProfile = -1,
                        });
                        farSite.Kernel.SetDirectInput(u, new float2(1f, 0f));
                        double minD = double.MaxValue;
                        for (int f = 0; f < 100; f++)
                        {
                            farSite.Kernel.Step(Dt, f * Dt);
                            farSite.Kernel.TryGetPosition(u, out double2 p);
                            minD = math.min(minD, math.distance(p, new double2(farTargetCircle.x, farTargetCircle.y)));
                        }
                        farMinDist = minD;
                        farBlocked = minD >= farTargetCircle.z + 0.20;
                    }
                    TerrainV6ObstacleBridge.ResetActiveUnitSyncCache();
                    Expect(firstSync && !secondSync && farBlocked,
                        "C17 500m 外镜头无关同步（稳态零拷贝）且远端单位受阻",
                        $"first={firstSync}, second={secondSync}, obsR={farTargetCircle.z:F2}, minDist={farMinDist:F3}");

                    // C14b: 100 活跃单位跨 16 Chunk 同步预算断言（稳态必须 < 1.0ms）
                    var spreadUnits = new List<float2>(100);
                    for (int u = 0; u < 100; u++)
                    {
                        int gx = (u % 4) * 64 + 16;
                        int gz = ((u / 4) % 4) * 64 + 16;
                        spreadUnits.Add(new float2(coreX + gx, coreZ + gz));
                    }
                    bool coldSync = TerrainV6ObstacleBridge.SyncActiveUnitObstacles(farSite, source, spreadUnits);
                    var perfSw = Stopwatch.StartNew();
                    bool warmSync = false;
                    for (int k = 0; k < 20; k++)
                    {
                        warmSync |= TerrainV6ObstacleBridge.SyncActiveUnitObstacles(farSite, source, spreadUnits);
                    }
                    perfSw.Stop();
                    double warmAvgMs = perfSw.Elapsed.TotalMilliseconds / 20.0;
                    TerrainV6ObstacleBridge.ResetActiveUnitSyncCache();
                    Expect(coldSync && !warmSync && warmAvgMs < 1.0,
                        "C14b 100 单位跨 16 Chunk 稳态零拷贝障碍同步耗时 < 1.0ms",
                        $"warmAvgMs={warmAvgMs:F4}ms");
                }
            }
            catch (Exception ex)
            {
                Expect(false, "自检运行异常", ex.Message);
            }

            if (failures.Count == 0)
            {
                Debug.Log($"{Prefix} 全部通过 ({checks}/{checks})");
            }
            else
            {
                Debug.LogError($"{Prefix} 失败 {failures.Count}/{checks}");
            }

            if (exitOnFinish)
            {
                EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
            }
            return failures.Count == 0;
        }
    }
}
