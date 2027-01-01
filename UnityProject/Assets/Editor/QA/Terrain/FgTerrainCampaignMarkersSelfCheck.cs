using System;
using System.Collections.Generic;
using System.IO;
using BinGames.TerrainVisual.GenV6;
using GameLogic;
using GameLogic.Campaign;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Terrain;
using UnityEditor;
using UnityEngine;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 里程碑 1 专项自检：
    /// 1) 正式战役 GenV6 与地球美术包绑定不冲毁种子/核心、先绑定后创建自动生效、退局成对清理零悬空引用；
    /// 2) WorldPlanetView 首帧与跨种子重建不误删 AmbientDust、不提前卸载美术包；
    /// 3) 全部 12+ 大地图正式地标 Prefab 真实存在、无 Collider 残留、严格贴地（SampleContinuousHeight + OriginOffset.y）；
    /// 4) RaidMarker 双渲染器同材质兼容性红线、RelicMarker 回收态缩放+MPB 区分、诱饵未识破不穿帮、焦痕/保护圈为柔和 Quad 贴花。
    /// </summary>
    public static class FgTerrainCampaignMarkersSelfCheck
    {
        private const string EarthArtPackPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_artpack.asset";

        private static readonly string[] RequiredPrefabKeys =
        {
            "env_prop_relic_base",
            "env_prop_resource_cache_base",
            "env_prop_data_terminal_base",
            "enm_neutral_decoy_terminal_base",
            "env_prop_outpost_base",
            "env_prop_outpost_foundry",
            "env_prop_outpost_silent",
            "env_prop_outpost_pristine",
            "env_prop_outpost_overclocked",
            "env_prop_outpost_whitetide",
            "env_prop_scout_nest_base",
            "env_prop_scout_nest_foundry",
            "env_prop_scout_nest_silent",
            "env_prop_scout_nest_pristine",
            "env_prop_scout_nest_overclocked",
            "env_prop_scout_nest_whitetide",
            "env_prop_antiair_site_base",
            "env_landmark_foundry_armored_gate_base",
            "env_landmark_foundry_blast_furnace_base",
            "env_landmark_foundry_bunker_base",
            "env_prop_slab_steel_base",
            "env_landmark_silent_relay_entrance_base",
            "env_landmark_overclocked_datacenter_entrance_base",
        };

        private static readonly Dictionary<string, GameObject> PrefabCache = new Dictionary<string, GameObject>(StringComparer.Ordinal);

        [MenuItem("QA/Terrain/GenV6 战役地标与美术包自检", false, 315)]
        public static void RunMenu()
        {
            bool ok = RunChecks(out List<string> failures);
            if (ok)
            {
                Debug.Log("[FgTerrainCampaignMarkersSelfCheck] PASS (all checks green)");
            }
            else
            {
                Debug.LogError("[FgTerrainCampaignMarkersSelfCheck] FAIL:\n- " + string.Join("\n- ", failures));
            }
        }

        public static void RunAll()
        {
            bool ok = RunChecks(out List<string> failures);
            if (ok)
            {
                Debug.Log("[FgTerrainCampaignMarkersSelfCheck] PASS (all checks green)");
            }
            else
            {
                Debug.LogError("[FgTerrainCampaignMarkersSelfCheck] FAIL:\n- " + string.Join("\n- ", failures));
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        public static bool RunChecks(out List<string> failures)
        {
            failures = new List<string>();
            PrefabCache.Clear();
            try
            {
                CheckAllPrefabKeysExist(failures);
                CheckBindArtPackPreservesSeedAndCore(failures);
                CheckPendingThemeAppliesOnCreateAndClears(failures);
                CheckWorldPlanetViewLifecycleAndMarkers(failures);
            }
            catch (Exception e)
            {
                failures.Add("Unhandled exception: " + e);
            }
            finally
            {
                WorldPlanetView.Shutdown();
                WorldPlanetView.EditorPrefabResolver = null;
                TerrainV6CampaignBridge.ClearPlanetArtPack("earth");
                HomeGridService.Invalidate();
                PrefabCache.Clear();
                BinGames.Sim.ViewOrigin.Reset();
            }
            return failures.Count == 0;
        }

        private static GameObject ResolvePrefab(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            if (PrefabCache.TryGetValue(key, out GameObject cached) && cached != null) return cached;
            string[] folders = { "Assets/GameRes/Raw/Scenes/Environment", "Assets/GameRes/Raw/Actor/Enemy" };
            string[] guids = AssetDatabase.FindAssets($"{key} t:Prefab", folders);
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.Equals(Path.GetFileNameWithoutExtension(path), key, StringComparison.Ordinal))
                {
                    var pf = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (pf != null)
                    {
                        PrefabCache[key] = pf;
                        return pf;
                    }
                }
            }
            return null;
        }

        private static void CheckAllPrefabKeysExist(List<string> failures)
        {
            foreach (string key in RequiredPrefabKeys)
            {
                if (ResolvePrefab(key) == null)
                {
                    failures.Add($"Missing formal marker prefab on disk: {key}");
                }
            }
        }

        private static void CheckBindArtPackPreservesSeedAndCore(List<string> failures)
        {
            var pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(EarthArtPackPath);
            if (pack == null)
            {
                failures.Add("Missing planet_earth_artpack.asset at " + EarthArtPackPath);
                return;
            }

            const uint expectedSeed = 20261229u;
            const int expectedCoreX = 12;
            const int expectedCoreY = -8;
            PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", expectedSeed, expectedCoreX, expectedCoreY, startGuarantee: true);
            int revBefore = ctx.Revision;

            TerrainV6CampaignBridge.BindPlanetArtPack("earth", pack, TerrainVisualMode.Formal);

            if (!PlanetRuntimeRegistry.TryGet("earth", out PlanetRuntimeContext after))
            {
                failures.Add("PlanetRuntimeRegistry.TryGet failed after BindPlanetArtPack");
                return;
            }
            if (after.PlanetData.Config.WorldSeed != expectedSeed ||
                after.PlanetData.Config.CoreX != expectedCoreX ||
                after.PlanetData.Config.CoreY != expectedCoreY)
            {
                failures.Add($"BindPlanetArtPack corrupted seed/core: got seed={after.PlanetData.Config.WorldSeed}, core=({after.PlanetData.Config.CoreX},{after.PlanetData.Config.CoreY})");
            }
            if (after.Revision != revBefore)
            {
                failures.Add($"BindPlanetArtPack triggered unexpected Rebuild (rev {revBefore} -> {after.Revision})");
            }
            if (after.VisualTheme == null || after.VisualTheme.Mode != TerrainVisualMode.Formal)
            {
                failures.Add("BindPlanetArtPack did not apply Formal VisualTheme");
            }

            TerrainV6CampaignBridge.ClearPlanetArtPack("earth");
            if (after.VisualTheme != null && after.VisualTheme.Mode != TerrainVisualMode.Whitebox)
            {
                failures.Add("ClearPlanetArtPack did not fall back to Whitebox to clear dangling ArtPack ref");
            }
        }

        private static void CheckPendingThemeAppliesOnCreateAndClears(List<string> failures)
        {
            var pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(EarthArtPackPath);
            if (pack == null) return;

            PlanetRuntimeRegistry.DisposeAll();
            TerrainV6CampaignBridge.ClearPlanetArtPack("earth");
            TerrainV6CampaignBridge.BindPlanetArtPack("earth", pack, TerrainVisualMode.Formal);

            if (PlanetRuntimeRegistry.TryGet("earth", out _))
            {
                failures.Add("BindPlanetArtPack must NOT eagerly create a seed=1u context before campaign creation");
            }

            PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", 88421u, 4, -6, true);
            if (ctx.PlanetData.Config.WorldSeed != 88421u)
            {
                failures.Add("Pending theme creation produced wrong seed: " + ctx.PlanetData.Config.WorldSeed);
            }
            if (ctx.VisualTheme == null || ctx.VisualTheme.Mode != TerrainVisualMode.Formal)
            {
                failures.Add("Pending Formal theme was not applied automatically on GetOrCreate");
            }

            TerrainV6CampaignBridge.ClearPlanetArtPack("earth");
        }

        private static void CheckWorldPlanetViewLifecycleAndMarkers(List<string> failures)
        {
            var pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(EarthArtPackPath);
            if (pack == null) return;

            WorldPlanetView.EditorPrefabResolver = ResolvePrefab;
            TerrainV6CampaignBridge.BindPlanetArtPack("earth", pack, TerrainVisualMode.Formal);

            CampaignState c1 = MainMenuUI.BuildNewCampaignState(
                "m1-marker-check-1",
                20261229,
                WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId),
                DifficultyService.Preset(DifficultyService.Standard));
            c1.Grid.TerrainSourceId = TerrainV6GridSource.Id;
            HomeGridService.MapFor(c1);
            GridCell core1 = HomeGridService.CorePivot(c1);
            // 揭开核心周边迷雾以便遗迹/据点/锚点生成标记
            HomeGridService.RevealArea(c1, new Vector2(core1.X, core1.Y), 96f);

            // 造一个行进中的突袭队伍检验 RaidMarker 双渲染器红线
            TransitGroupRecord raid = WorldTransitSystem.Dispatch(c1, TransitGroupKind.Raid, "foundry", 2, core1.X + 8, core1.Y, core1.X, core1.Y);

            WorldPlanetView.SetVisible(true);
            WorldPlanetView.Tick(c1, core1);

            if (!WorldPlanetView.GenV6Active)
            {
                failures.Add("WorldPlanetView.GenV6Active is false after Tick");
            }
            if (!WorldPlanetView.HasAmbientDust)
            {
                failures.Add("TerrainV6_AmbientDust was unexpectedly disposed on first TickGenV6");
            }
            if (WorldPlanetView.GenV6Presenter?.Context?.VisualTheme?.Mode != TerrainVisualMode.Formal)
            {
                failures.Add("GenV6Presenter did not retain Formal theme on first TickGenV6");
            }

            // 跨种子重建检验：不能误杀 AmbientDust、不能丢失 Formal theme
            CampaignState c2 = MainMenuUI.BuildNewCampaignState(
                "m1-marker-check-2",
                20261230,
                WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId),
                DifficultyService.Preset(DifficultyService.Standard));
            c2.Grid.TerrainSourceId = TerrainV6GridSource.Id;
            GridCell core2 = HomeGridService.CorePivot(c2);
            HomeGridService.MapFor(c2);
            HomeGridService.RevealArea(c2, new Vector2(core2.X, core2.Y), 96f);
            WorldPlanetView.Tick(c2, core2);

            if (!WorldPlanetView.HasAmbientDust)
            {
                failures.Add("TerrainV6_AmbientDust was unexpectedly disposed after cross-seed rebuild");
            }
            if (WorldPlanetView.GenV6Presenter?.Context?.VisualTheme?.Mode != TerrainVisualMode.Formal)
            {
                failures.Add("Formal theme was lost after cross-seed rebuild");
            }

            // 切回 c1 验证 RaidMarker 兼容性与贴地、无 Collider
            WorldPlanetView.Tick(c1, core1);
            if (raid != null)
            {
                GameObject raidGo = GameObject.Find("RaidMarker_" + raid.GroupId);
                if (raidGo == null)
                {
                    failures.Add("Missing RaidMarker_" + raid.GroupId);
                }
                else
                {
                    Renderer[] renderers = raidGo.GetComponentsInChildren<Renderer>();
                    if (renderers.Length != 2 || renderers[0].sharedMaterial != renderers[1].sharedMaterial)
                    {
                        failures.Add($"RaidMarker invariant violated: rendererCount={renderers.Length}");
                    }
                    AssertGrounded(raidGo, (float)raid.PosX, (float)raid.PosY, "RaidMarker", failures);
                }
            }

            // 扫描所有 [PlanetView] 标记根确认无残留 Collider
            GameObject pv = GameObject.Find("[PlanetView]");
            if (pv != null)
            {
                foreach (Transform ch in pv.transform)
                {
                    if (ch.name.StartsWith("RelicMarker_") || ch.name.StartsWith("OutpostMarker_") ||
                        ch.name.StartsWith("PatrolMarker_") || ch.name.StartsWith("AnchorMarker_") ||
                        ch.name.StartsWith("RaidMarker_"))
                    {
                        Collider[] cols = ch.GetComponentsInChildren<Collider>(true);
                        if (cols.Length > 0)
                        {
                            failures.Add($"Marker {ch.name} retained {cols.Length} Collider(s)");
                        }
                    }
                }
            }

            // 专项断言：正式 Prefab 挂载（非降级 Cube）、贴地误差 <= 0.05m、Relic 回收态缩放+MPB、诱饵未识破防穿帮 & Quad 贴花
            CheckFormalMarkersAndStates(c1, core1, failures);

            // Shutdown 成对清理校验
            WorldPlanetView.Shutdown();
            if (WorldPlanetView.LoadedMarkerPrefabCount != 0 || WorldPlanetView.OwnedYooMarkerPrefabCount != 0 || WorldPlanetView.HasBoundEarthArtPack)
            {
                failures.Add("WorldPlanetView.Shutdown failed to clear marker prefab caches or earth art pack");
            }
            if (PlanetRuntimeRegistry.TryGet("earth", out PlanetRuntimeContext post) &&
                post.VisualTheme != null && post.VisualTheme.Mode != TerrainVisualMode.Whitebox)
            {
                failures.Add("WorldPlanetView.Shutdown left non-Whitebox dangling VisualTheme in PlanetRuntimeRegistry");
            }
        }

        private static void CheckFormalMarkersAndStates(CampaignState s, GridCell core, List<string> failures)
        {
            var features = new List<WorldFeature>(64);
            WorldGenQuery.FeaturesIn(s, core.X - 512, core.Y - 512, core.X + 512, core.Y + 512, features);

            // ① 遗迹点：正式 Prefab、贴地误差 <= 0.05m、回收态缩放变化与 HasPropertyBlock()
            WorldFeature relic = features.Find(f => f.Kind == WorldFeatureKind.Relic);
            if (relic == null)
            {
                failures.Add("No Relic feature found in [-512..512] to verify formal marker");
            }
            else
            {
                HomeGridService.RevealArea(s, new Vector2(relic.X, relic.Y), 32f);
                WorldPlanetView.Tick(s, new GridCell(relic.X, relic.Y));
                GameObject relicGo = GameObject.Find("RelicMarker_" + relic.Id);
                string key = WorldPlanetView.MarkerKeyOf(relic.Id);
                if (relicGo == null || key != "env_prop_relic_base")
                {
                    failures.Add($"Relic marker did not bind formal prefab: go={relicGo != null}, key='{key}'");
                }
                else
                {
                    AssertGrounded(relicGo, relic.X, relic.Y, "RelicMarker", failures);
                    Transform body = relicGo.transform.Find("Obelisk");
                    if (body == null || IsPrimitiveCubeMesh(body))
                    {
                        failures.Add("RelicMarker body fell back to primitive Cube instead of formal prefab");
                    }
                    else
                    {
                        float scaleBefore = body.localScale.y;
                        HomeExplorationState st = HomeExplorationService.StateOf(s);
                        if (st != null)
                        {
                            var rec = new List<string>(st.RelicsRecovered ?? Array.Empty<string>()) { relic.Id };
                            st.RelicsRecovered = rec.ToArray();
                            HomeExplorationService.Touch();
                            WorldPlanetView.Tick(s, new GridCell(relic.X, relic.Y));
                            float scaleAfter = body.localScale.y;
                            if (scaleAfter >= scaleBefore * 0.9f)
                            {
                                failures.Add($"Recovered Relic scale did not shrink: before={scaleBefore:F3}, after={scaleAfter:F3}");
                            }
                            Renderer rr = body.GetComponentInChildren<Renderer>();
                            if (rr == null || !rr.HasPropertyBlock())
                            {
                                failures.Add("Recovered Relic renderer did not apply MaterialPropertyBlock");
                            }
                        }
                        else
                        {
                            failures.Add("HomeExplorationService.StateOf returned null for Relic recovery test");
                        }
                    }
                }
            }

            // ② 诱饵终端：未识破保持 env_prop_data_terminal_base，识破后切换 enm_neutral_decoy_terminal_base，焦痕必须是 Quad
            WorldFeature decoy = features.Find(f => f.Kind == WorldFeatureKind.Terminal && DecoyTerminalService.IsDecoy(s, f));
            if (decoy != null)
            {
                HomeGridService.RevealArea(s, new Vector2(decoy.X, decoy.Y), 32f);
                WorldPlanetView.Tick(s, new GridCell(decoy.X, decoy.Y));
                string keyBefore = WorldPlanetView.MarkerKeyOf(decoy.Id);
                if (keyBefore != "env_prop_data_terminal_base")
                {
                    failures.Add($"Unidentified decoy leaked appearance: key='{keyBefore}'");
                }
                if (DecoyTerminalService.VariantOf(s, decoy) == DecoyTerminalService.VariantAmbush)
                {
                    GameObject dGo = GameObject.Find("RelicMarker_" + decoy.Id);
                    Transform scorch = dGo != null ? dGo.transform.Find("DecoyTellRoot/DecoyScorch") : null;
                    MeshFilter smf = scorch != null ? scorch.GetComponent<MeshFilter>() : null;
                    if (smf == null || smf.sharedMesh == null || !smf.sharedMesh.name.Contains("Quad"))
                    {
                        failures.Add($"DecoyScorch must use soft Quad decal, got mesh='{smf?.sharedMesh?.name ?? "null"}'");
                    }
                }
                DecoyTerminalService.OnScanned(s, decoy.Id, 0);
                WorldPlanetView.Tick(s, new GridCell(decoy.X, decoy.Y));
                string keyAfter = WorldPlanetView.MarkerKeyOf(decoy.Id);
                if (keyAfter != "enm_neutral_decoy_terminal_base")
                {
                    failures.Add($"Identified decoy did not switch to decoy prefab: key='{keyAfter}'");
                }
            }

            // ③ 敌方据点：正式 Prefab、非降级 Cube、贴地误差 <= 0.05m
            OutpostRecord outpost = WorldOutpostSystem.SpawnRemnant(s, "m1check:outpost", "foundry", new GridCell(core.X + 14, core.Y + 6), 1, 2);
            if (outpost != null)
            {
                HomeGridService.RevealArea(s, new Vector2(outpost.CellX, outpost.CellY), 32f);
                WorldPlanetView.Tick(s, new GridCell(outpost.CellX, outpost.CellY));
                GameObject opGo = GameObject.Find("OutpostMarker_" + outpost.OutpostId);
                string opKey = WorldPlanetView.MarkerKeyOf(outpost.OutpostId);
                if (opGo == null || !opKey.StartsWith("env_prop_outpost_", StringComparison.Ordinal))
                {
                    failures.Add($"Outpost marker did not bind formal prefab: go={opGo != null}, key='{opKey}'");
                }
                else
                {
                    AssertGrounded(opGo, outpost.CellX, outpost.CellY, "OutpostMarker", failures);
                    Transform tower = opGo.transform.Find("Tower");
                    if (tower == null || IsPrimitiveCubeMesh(tower))
                    {
                        failures.Add("OutpostMarker Tower fell back to primitive Cube");
                    }
                }
            }

            // ④ 室内入口锚点：正式入口门框 + 贴地 + ProtectRing 使用 Quad（非旧 Cylinder）
            WorldPlan plan = WorldGenService.PlanFor(s);
            PlannedAnchor indoor = plan?.Anchors.Find(a => !a.IsReserve && a.IsIndoorEntrance);
            if (indoor != null)
            {
                Vector2 entry = TerritoryAnchorChecks.EntryOf(s, indoor);
                HomeGridService.RevealArea(s, entry, 64f);
                WorldPlanetView.Tick(s, new GridCell(Mathf.RoundToInt(entry.x), Mathf.RoundToInt(entry.y)));
                GameObject anchorGo = GameObject.Find("AnchorMarker_" + indoor.Id);
                if (anchorGo == null)
                {
                    failures.Add("Missing indoor AnchorMarker_" + indoor.Id);
                }
                else
                {
                    Transform gate = anchorGo.transform.Find("GatePost");
                    if (gate == null || IsPrimitiveCubeMesh(gate))
                    {
                        failures.Add("Indoor AnchorMarker GatePost fell back to primitive Cube");
                    }
                    else
                    {
                        AssertGrounded(gate.gameObject, entry.x, entry.y, "AnchorGatePost", failures);
                    }
                    if (indoor.ProtectRadius > 0)
                    {
                        Transform ring = anchorGo.transform.Find("ProtectRing");
                        MeshFilter rmf = ring != null ? ring.GetComponent<MeshFilter>() : null;
                        if (rmf == null || rmf.sharedMesh == null || !rmf.sharedMesh.name.Contains("Quad"))
                        {
                            failures.Add($"ProtectRing must use soft Quad ring decal, got mesh='{rmf?.sharedMesh?.name ?? "null"}'");
                        }
                    }
                }
            }
        }

        private static void AssertGrounded(GameObject go, float wx, float wz, string label, List<string> failures)
        {
            if (WorldPlanetView.IsRealSphereActive
                && WorldPlanetView.TryProjectToSphereSurface(wx, 0f, wz, out Vector3 expPos, out _))
            {
                float err = Vector3.Distance(go.transform.position, expPos);
                if (err > 0.05f)
                {
                    failures.Add($"{label} not grounded on sphere: pos={go.transform.position}, expected={expPos}, err={err:F3}");
                }
                return;
            }
            float expectedY = WorldPlanetView.SampleGroundY(wx, wz);
            if (Mathf.Abs(go.transform.position.y - expectedY) > 0.05f)
            {
                failures.Add($"{label} not grounded: y={go.transform.position.y:F3}, expected={expectedY:F3}");
            }
        }

        private static bool IsPrimitiveCubeMesh(Transform t)
        {
            MeshFilter mf = t.GetComponent<MeshFilter>();
            return mf != null && mf.sharedMesh != null && mf.sharedMesh.name == "Cube";
        }
    }
}
