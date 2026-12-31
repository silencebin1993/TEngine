// PL-ART-01 / M2 自动化自检段（注册进 PresentationValidate.Segments），无 [MenuItem]。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using BinGames.Sim.Logistics;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Endgame;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Terrain;
using GameLogic.UI.Common;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Combat;
using GameLogic.View.Presentation.Indicators;
using GameLogic.View.Presentation.Vfx;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using static GameLogic.EditorTools.PresentationValidate;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class ArtResolveValidate
    {
        private const string MultiPartSampleAssetId = "mch_player_wheeled_base";
        private const string MultiPartSampleContentId = "chassis_wheel";
        private const string SecondarySampleAssetId = "bld_player_reclamation_core_base";
        private const string SecondarySampleContentId = "reclamation_core";
        private const string GroundScarSamplePath = "Assets/GameRes/Raw/Scenes/Environment/Textures";
        private const string UiArtRoot = "Assets/GameRes/Raw/UI/Art";

        private static readonly (string ContentId, string IconId)[] RequiredUiIcons =
        {
            ("supercomputer_core", "icn_itm_player_compute_remnant"),
            ("black_box", "icn_itm_player_blackbox"),
            ("swarm_drone", "icn_mch_player_swarm_drone"),
            ("chassis_colossus", "icn_mch_player_colossus"),
            ("chassis_burrow", "icn_mch_player_burrow"),
        };

        private static readonly (string ScarKind, int MarkKind, string FileName)[] RequiredGroundScars =
        {
            ("glazed", 2, "env_ground_glazed_texture.png"),
            ("frozen", 3, "env_ground_frozen_texture.png"),
            ("meltpit", 4, "env_ground_meltpit_texture.png"),
        };

        public static void Run()
        {
            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedArt = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);
            try
            {
                CheckMapRejection();
                CheckSingleInvalidFallback();
                CheckMultiPartSampleAndKeys();
                CheckLifecycleAndAsyncCancellation();
                CheckDisabledNoOpAndSimHash();
                CheckStaticSeams();
                CheckIconsGroundScarsAndRealMap();
                CheckBuildSiteAndScaledProps();
                CheckCalibratedBuildingsAndMissingBoss();
                CheckConstructionScaleRefreshAndGhostMaterial();
                CheckDefenseTurretSingleBaseAndSeating();
                CheckCombatFormSkipsDressedUnits();
                CheckLogisticsArtOverlayAll11Kinds();
                CheckArtMountDataAndMuzzleResolve();
                CheckPlanetGroundSamplerContract();
                CheckDroneArtPresenterLifecycle();
                CheckRoofViewFormalArtLifecycle();
                CheckMegastructure5StageContentIds();
                CheckSiteGenAndInteriorPrefabKeys();
                CheckVfxThirdPartyOverridesAndFlashReduction();
            }
            finally
            {
                BuildingArtStateHelper.Reset();
                BuildGhostArtPreview.ReleaseSharedMaterials();
                RaidEnemyArtPresenter.Clear();
                DroneArtPresenter.Clear();
                RoofView.Clear();
                VfxCueBinding.Unbind();
                ArtViewFactory.ClearAll();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
                ArtViewFactory.ResetOverrides();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, savedArt);
            }
        }

        public static void RunBatch()
        {
            Environment.SetEnvironmentVariable("PL_VALIDATE_SEGMENTS", "ArtResolve");
            PresentationValidate.RunAll();
        }

        // ── 1. 缺表 / 坏 JSON / 重复映射 → 100% 整表拒用回退，零未捕获异常 ──

        private static void CheckMapRejection()
        {
            bool threw = false;
            try
            {
                ArtContentMap missing = ArtContentMap.LoadFromJson(null, out string missingReason, out _);
                Expect(!missing.IsValid && missing.EntryCount == 0 && missingReason == ArtResolveReason.MapMissing && missing.ErrorReason == ArtResolveReason.MapMissing,
                    $"缺表（null/空串）整表拒用并返回 {ArtResolveReason.MapMissing}（实际 {missingReason}，条目 {missing.EntryCount}）");

                ArtContentMap badJson = ArtContentMap.LoadFromJson("{ broken json", out string badReason, out _);
                Expect(!badJson.IsValid && badJson.EntryCount == 0 && badReason == ArtResolveReason.MapInvalid && badJson.ErrorReason == ArtResolveReason.MapInvalid,
                    $"坏 JSON 整表拒用并返回 {ArtResolveReason.MapInvalid}（实际 {badReason}，条目 {badJson.EntryCount}）");

                ArtContentMap emptyArr = ArtContentMap.LoadFromJson("{\"version\":1,\"entries\":[]}", out string emptyReason, out _);
                Expect(!emptyArr.IsValid && emptyArr.EntryCount == 0 && emptyReason == ArtResolveReason.MapInvalid,
                    $"空 entries 整表拒用并返回 {ArtResolveReason.MapInvalid}（实际 {emptyReason}）");

                const string dupJson = "{\"version\":1,\"entries\":[" +
                                       "{\"contentId\":\"chassis_wheel\",\"kind\":\"chassis\",\"catalogKey\":\"mch_player_wheeled_base\",\"note\":\"a\"}," +
                                       "{\"contentId\":\"chassis_wheel\",\"kind\":\"chassis\",\"catalogKey\":\"mch_player_tracked_base\",\"note\":\"b\"}" +
                                       "]}";
                ArtContentMap dupMap = ArtContentMap.LoadFromJson(dupJson, out string dupReason, out _);
                Expect(!dupMap.IsValid && dupMap.EntryCount == 0 && dupReason == ArtResolveReason.MapInvalid && dupMap.ErrorReason == ArtResolveReason.MapInvalid,
                    $"重复 contentId 映射整表拒用并返回 {ArtResolveReason.MapInvalid}（实际 {dupReason}，条目 {dupMap.EntryCount}）");

                // 通过 DressAsync 实测：缺表源 → 回退诊断记录精确等于 ART_MAP_MISSING
                var source = new EditorArtAssetSource();
                source.ForceFail(ArtContentMap.Location);
                ArtViewFactory.SetAssetSource(source);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

                GameObject dummy = CreateCubeHitbox("test_map_missing", Vector3.one);
                try
                {
                    ArtInstanceHandle h = ArtViewFactory.DressAsync(dummy, "chassis", MultiPartSampleContentId, ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                    bool okRec = ArtViewFactory.TryGetRecord(dummy, out ArtViewFactory.DiagnosticRecord rec);
                    Expect(h == null && okRec && rec.Status == "Fallback" && rec.ReasonCode == ArtResolveReason.MapMissing,
                        $"运行时缺表回退原因精确等于 {ArtResolveReason.MapMissing}（实际 {rec?.ReasonCode}）");
                    Expect(dummy.transform.Find(ArtViewFactory.AnchorName) == null, "缺表时零创建 ArtAnchor");
                }
                finally
                {
                    ArtViewFactory.Undress(dummy);
                    Object.DestroyImmediate(dummy);
                    ArtViewFactory.ResetOverrides();
                }

                // 通过 SetContentMap 注入重复表 → 100% 拒用且回退原因精确等于 ART_MAP_INVALID
                ArtViewFactory.SetAssetSource(new EditorArtAssetSource());
                ArtViewFactory.SetContentMap(dupMap);
                GameObject dummy2 = CreateCubeHitbox("test_map_dup", Vector3.one);
                try
                {
                    ArtInstanceHandle h2 = ArtViewFactory.DressAsync(dummy2, "chassis", MultiPartSampleContentId, ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                    bool okRec2 = ArtViewFactory.TryGetRecord(dummy2, out ArtViewFactory.DiagnosticRecord rec2);
                    Expect(h2 == null && okRec2 && rec2.Status == "Fallback" && rec2.ReasonCode == ArtResolveReason.MapInvalid,
                        $"运行时重复表回退原因精确等于 {ArtResolveReason.MapInvalid}（实际 {rec2?.ReasonCode}）");
                }
                finally
                {
                    ArtViewFactory.Undress(dummy2);
                    Object.DestroyImmediate(dummy2);
                    ArtViewFactory.ResetOverrides();
                }
            }
            catch (Exception ex)
            {
                threw = true;
                Expect(false, $"CheckMapRejection 捕获到未预期异常：{ex}");
            }

            Expect(!threw, "缺表/坏 JSON/重复映射全流程零未捕获异常");
        }

        // ── 2. 单个无效地址 → 仅该实体回退，同场另一正常映射照常加载成功 ──

        private static void CheckSingleInvalidFallback()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            const string json = "{\"version\":1,\"entries\":[" +
                                "{\"contentId\":\"bad_asset\",\"kind\":\"building\",\"catalogKey\":\"nonexistent_asset_xyz\",\"note\":\"bad\"}," +
                                "{\"contentId\":\"reclamation_core\",\"kind\":\"building\",\"catalogKey\":\"bld_player_reclamation_core_base\",\"note\":\"ok\"}" +
                                "]}";
            ArtContentMap map = ArtContentMap.LoadFromJson(json, out _, out _);
            ArtViewFactory.SetContentMap(map);

            GameObject badGo = CreateCubeHitbox("test_bad_asset", new Vector3(3f, 2f, 3f));
            GameObject unboundGo = CreateCubeHitbox("test_unbound", new Vector3(3f, 2f, 3f));
            GameObject goodGo = CreateCubeHitbox("test_good_asset", new Vector3(4f, 2.5f, 4f));
            try
            {
                ArtInstanceHandle badH = ArtViewFactory.DressAsync(badGo, "building", "bad_asset", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                ArtInstanceHandle unboundH = ArtViewFactory.DressAsync(unboundGo, "building", "definitely_unbound_id", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                ArtInstanceHandle goodH = ArtViewFactory.DressAsync(goodGo, "building", SecondarySampleContentId, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();

                bool hasBadRec = ArtViewFactory.TryGetRecord(badGo, out ArtViewFactory.DiagnosticRecord badRec);
                bool hasUnboundRec = ArtViewFactory.TryGetRecord(unboundGo, out ArtViewFactory.DiagnosticRecord unboundRec);
                bool hasGoodRec = ArtViewFactory.TryGetRecord(goodGo, out ArtViewFactory.DiagnosticRecord goodRec);

                Expect(badH == null && hasBadRec && badRec.ReasonCode == ArtResolveReason.AssetNotFound && badGo.GetComponent<MeshRenderer>().enabled,
                    $"无效地址仅该实体回退 {ArtResolveReason.AssetNotFound} 且保留原 MeshRenderer（实际 {badRec?.ReasonCode}）");
                Expect(unboundH == null && hasUnboundRec && unboundRec.ReasonCode == ArtResolveReason.SlotUnbound && unboundGo.GetComponent<MeshRenderer>().enabled,
                    $"未绑定 contentId 仅该实体回退 {ArtResolveReason.SlotUnbound} 且保留原 MeshRenderer（实际 {unboundRec?.ReasonCode}）");
                Expect(goodH != null && goodH.HasActiveArt && hasGoodRec && goodRec.Status == "Active" && !goodGo.GetComponent<MeshRenderer>().enabled,
                    $"同场正常映射 {SecondarySampleAssetId} 照常加载成功且隐藏原 Cube MeshRenderer");
            }
            finally
            {
                ArtViewFactory.Undress(badGo);
                ArtViewFactory.Undress(unboundGo);
                ArtViewFactory.Undress(goodGo);
                Object.DestroyImmediate(badGo);
                Object.DestroyImmediate(unboundGo);
                Object.DestroyImmediate(goodGo);
                Expect(source.ActiveHandleCount == 0, $"单实体回退用例收尾后 ActiveHandleCount 归零（实际 {source.ActiveHandleCount}）");
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 3. 真实正式多部件样本（>=5 MeshFilter）+ 三段键 + 裸 part_id 拒绝 ──

        private static void CheckMultiPartSampleAndKeys()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            Expect(map != null && map.IsValid, $"加载真实 art_content_map.json 供多部件测试（条目 {map?.EntryCount ?? 0}）");
            if (map == null || !map.IsValid)
            {
                ArtViewFactory.ResetOverrides();
                return;
            }

            ArtViewFactory.SetContentMap(map);
            GameObject unit = CreateCapsuleHitbox("test_multipart_wheeled");
            try
            {
                ArtInstanceHandle h = ArtViewFactory.DressAsync(unit, "chassis", MultiPartSampleContentId, ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                Expect(h != null && h.HasActiveArt, $"真实多部件样本 {MultiPartSampleAssetId} 装配成功");
                if (h == null) return;

                MeshFilter[] filters = h.GetComponentsInChildren<MeshFilter>(true);
                MeshRenderer[] renderers = h.GetComponentsInChildren<MeshRenderer>(true);
                Expect(filters.Length >= 5 && renderers.Length == filters.Length,
                    $"多部件样本 MeshFilter >= 5 且渲染器数 == MeshFilter 数（MF={filters.Length}, MR={renderers.Length}）");

                bool allUnitScale = true;
                string badScale = null;
                foreach (Transform t in h.transform.GetComponentsInChildren<Transform>(true))
                {
                    if (t == h.transform) continue;
                    if (Vector3.Distance(t.localScale, Vector3.one) > 1e-4f)
                    {
                        allUnitScale = false;
                        badScale = $"{t.name}={t.localScale}";
                        break;
                    }
                }
                Expect(allUnitScale, $"多部件样本全部子部件 localScale == (1,1,1){(badScale != null ? "（违规：" + badScale + "）" : string.Empty)}");

                MeshFilter firstMf = filters.FirstOrDefault(f => f != null && !string.IsNullOrEmpty(f.gameObject.name));
                string samplePartId = firstMf != null ? firstMf.gameObject.name : string.Empty;
                bool hitThreePart = h.PartIndex.TryGet(ArtPartIndex.RootSocketId, MultiPartSampleAssetId, samplePartId, out Transform found);
                Expect(hitThreePart && found == firstMf.transform && h.PartIndex.Count == filters.Length,
                    $"三段键 ({ArtPartIndex.RootSocketId}, {MultiPartSampleAssetId}, {samplePartId}) 唯一命中且索引数 {h.PartIndex.Count} == {filters.Length}");

                bool bareOk = h.PartIndex.TryGetByBarePartId(samplePartId, out Transform bareT, out string bareReason);
                Expect(!bareOk && bareT == null && bareReason == ArtResolveReason.BarePartKeyRejected,
                    $"裸 part_id 查询被拒并返回 {ArtResolveReason.BarePartKeyRejected}（实际 {bareReason}）");
            }
            finally
            {
                ArtViewFactory.Undress(unit);
                Object.DestroyImmediate(unit);
                Expect(source.ActiveHandleCount == 0, $"多部件样本收尾后 ActiveHandleCount 归零（实际 {source.ActiveHandleCount}）");
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 4. 生命周期重复拆建 50 次 & 异步加载途中销毁/切区防复活 ──

        private static void CheckLifecycleAndAsyncCancellation()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "生命周期测试缺少有效 art_content_map.json");
                ArtViewFactory.ResetOverrides();
                return;
            }

            ArtViewFactory.SetContentMap(map);
            int baseline = source.ActiveHandleCount;
            GameObject bld = CreateCubeHitbox("test_leak_building", new Vector3(4f, 3f, 4f));
            try
            {
                for (int i = 0; i < 50; i++)
                {
                    ArtInstanceHandle h = ArtViewFactory.DressAsync(bld, "building", SecondarySampleContentId, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    if (h == null || !h.HasActiveArt)
                    {
                        Expect(false, $"第 {i + 1} 次 Dress 失败");
                        return;
                    }

                    if ((i & 1) == 0)
                    {
                        ArtViewFactory.Undress(bld);
                    }
                    else
                    {
                        Object.DestroyImmediate(h.gameObject);
                    }
                }

                Expect(source.ActiveHandleCount == baseline && baseline == 0,
                    $"同一建筑反复 Dress + Undress/DestroyImmediate 50 次后 ActiveHandleCount 归零（基线 {baseline} → 实测 {source.ActiveHandleCount}）");
            }
            finally
            {
                ArtViewFactory.Undress(bld);
                Object.DestroyImmediate(bld);
            }

            // 异步途中销毁对象：绝不复活、句柄归零
            var gateDestroy = new UniTaskCompletionSource();
            source.AsyncHook = loc => loc == SecondarySampleAssetId ? gateDestroy.Task : UniTask.CompletedTask;
            GameObject doomed = CreateCubeHitbox("test_async_destroy", new Vector3(3f, 2f, 3f));
            UniTask<ArtInstanceHandle> taskDestroy = ArtViewFactory.DressAsync(doomed, "building", SecondarySampleContentId, ArtAnchorLayout.BuildingCube);
            Object.DestroyImmediate(doomed);
            gateDestroy.TrySetResult();
            ArtInstanceHandle revived1 = taskDestroy.GetAwaiter().GetResult();
            Expect(revived1 == null && source.ActiveHandleCount == 0,
                $"异步加载途中销毁目标对象：绝不复活且句柄归零（handle={revived1}, handles={source.ActiveHandleCount}）");

            // 异步途中切区递增 WorldGeneration：绝不复活、句柄归零
            var gateGen = new UniTaskCompletionSource();
            source.AsyncHook = loc => loc == SecondarySampleAssetId ? gateGen.Task : UniTask.CompletedTask;
            GameObject switched = CreateCubeHitbox("test_async_gen", new Vector3(3f, 2f, 3f));
            try
            {
                UniTask<ArtInstanceHandle> taskGen = ArtViewFactory.DressAsync(switched, "building", SecondarySampleContentId, ArtAnchorLayout.BuildingCube);
                ArtViewFactory.BumpWorldGeneration();
                gateGen.TrySetResult();
                ArtInstanceHandle revived2 = taskGen.GetAwaiter().GetResult();
                Expect(revived2 == null && switched.transform.Find(ArtViewFactory.AnchorName) == null && source.ActiveHandleCount == 0,
                    $"异步加载途中递增 WorldGeneration：绝不复活、零残留锚点、句柄归零（handles={source.ActiveHandleCount}）");
            }
            finally
            {
                source.ClearOverrides();
                ArtViewFactory.Undress(switched);
                Object.DestroyImmediate(switched);
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 5. 零破坏（pl.art 关不改层级）与 sim 哈希开/关逐位相等 ──

        private static void CheckDisabledNoOpAndSimHash()
        {
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, false);

            GameObject b = CreateCubeHitbox("noop_b", new Vector3(2f, 2f, 2f));
            GameObject m = CreateCapsuleHitbox("noop_m");
            GameObject e = CreateCapsuleHitbox("noop_e");
            GameObject t = new GameObject("noop_t");
            try
            {
                int c0 = b.transform.childCount + m.transform.childCount + e.transform.childCount + t.transform.childCount;
                PresentationArt.DressBuilding(b, new BuildingRecord { BuildingId = "b1", BuildingTypeId = "reclamation_core" });
                PresentationArt.DressMachine(m, new MachineRecord { LogicId = 1, ChassisId = "chassis_wheel" });
                PresentationArt.DressEnemy(e, "enemy_scout");
                PresentationArt.DressTurret(t, "t1", "comp_gun", false);
                int c1 = b.transform.childCount + m.transform.childCount + e.transform.childCount + t.transform.childCount;
                Expect(c0 == 0 && c1 == 0 && PresentationArt.TryGetGroundScarTexture("glazed") == null,
                    $"pl.art 关时 4 个 Dress* 零新增子节点（{c0} → {c1}），TryGetGroundScarTexture 返回 null");
            }
            finally
            {
                Object.DestroyImmediate(b);
                Object.DestroyImmediate(m);
                Object.DestroyImmediate(e);
                Object.DestroyImmediate(t);
            }

            bool simOk = PresentationSimHash.CheckOnOff(out string detail, new PresentationArtModule());
            Expect(simOk, $"pl.art 开/关 PresentationSimHash.CheckOnOff 四个 sim 哈希逐位相等：{detail}");
        }

        // ── 6. 静态接缝审计：7 处 PlaceholderSilhouette.Apply* + BuildBuildingVisual + TurretViews ──

        private static void CheckStaticSeams()
        {
            string regionsDir = Path.Combine(Application.dataPath, "GameScripts/HotFix/GameLogic/Campaign/Regions");
            int applyCount = 0;
            var missingApply = new List<string>();
            if (Directory.Exists(regionsDir))
            {
                foreach (string file in Directory.GetFiles(regionsDir, "*.cs", SearchOption.AllDirectories))
                {
                    string[] lines = File.ReadAllLines(file);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (!lines[i].Contains("PlaceholderSilhouette.Apply")) continue;
                        applyCount++;
                        string window = string.Join("\n", lines.Skip(i + 1).Take(3));
                        if (!window.Contains("PresentationArt.Dress"))
                        {
                            missingApply.Add($"{Path.GetFileName(file)}:{i + 1}");
                        }
                    }
                }
            }

            Expect(applyCount == 7 && missingApply.Count == 0,
                $"静态审计全部 7 处 PlaceholderSilhouette.Apply* 后已接 PresentationArt.Dress*（检出 {applyCount} 处，缺失：{string.Join(", ", missingApply)}）");

            string hvPath = Path.Combine(regionsDir, "HomeValleyController.cs");
            bool hvOk = false;
            if (File.Exists(hvPath))
            {
                string hvText = File.ReadAllText(hvPath);
                int idx = hvText.IndexOf("private void BuildBuildingVisual(", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    int openBrace = hvText.IndexOf('{', idx);
                    int endIdx = -1;
                    if (openBrace >= 0)
                    {
                        int depth = 0;
                        for (int i = openBrace; i < hvText.Length; i++)
                        {
                            if (hvText[i] == '{') depth++;
                            else if (hvText[i] == '}')
                            {
                                depth--;
                                if (depth == 0) { endIdx = i; break; }
                            }
                        }
                    }
                    string body = endIdx > idx
                        ? hvText.Substring(idx, endIdx - idx + 1)
                        : hvText.Substring(idx, Math.Min(3200, hvText.Length - idx));
                    hvOk = body.Contains("PresentationArt.DressBuilding(");
                }
            }
            Expect(hvOk, "HomeValleyController.BuildBuildingVisual 已接入 PresentationArt.DressBuilding");

            string tvPath = Path.Combine(Application.dataPath, "GameScripts/HotFix/GameLogic/View/TurretViews.cs");
            bool tvOk = File.Exists(tvPath) && File.ReadAllText(tvPath).Contains("PresentationArt.DressTurret(");
            Expect(tvOk, "TurretViews（CreateHead / SyncMorph）已接入 PresentationArt.DressTurret");
        }

        // ── 7. 5 张新 UI 图标 + 3 张战痕地面贴图 + GroundScarVisuals + 真实 art_content_map.json ──

        private static void CheckIconsGroundScarsAndRealMap()
        {
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            // 5 张新增 UI 图标
            var iconProblems = new List<string>();
            foreach ((string contentId, string iconId) in RequiredUiIcons)
            {
                string pngPath = Path.Combine(UiArtRoot, iconId + ".png");
                if (!File.Exists(pngPath))
                {
                    iconProblems.Add($"缺文件 {pngPath}");
                }
                string resolved = ContentIcons.IconIdFor(contentId);
                if (resolved != iconId)
                {
                    iconProblems.Add($"{contentId}→{resolved}(应 {iconId})");
                }
            }
            Expect(iconProblems.Count == 0,
                $"5 张新增 UI 图标文件存在且 pl.art 开时 ContentIcons.IconIdFor 全部命中（异常：{string.Join("；", iconProblems)}）");

            // 3 张无缝战痕地面贴图 + TryGetGroundScarTexture + GroundScarVisuals
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            var scarRecords = new List<GroundMarkRecord>();
            var scarProblems = new List<string>();
            for (int i = 0; i < RequiredGroundScars.Length; i++)
            {
                var (scarKind, markKind, fileName) = RequiredGroundScars[i];
                string texPath = Path.Combine(GroundScarSamplePath, fileName);
                if (!File.Exists(texPath))
                {
                    scarProblems.Add($"缺文件 {texPath}");
                }

                Texture2D loaded = PresentationArt.PreloadGroundScarTextureAsync(scarKind).GetAwaiter().GetResult();
                Texture2D syncHit = PresentationArt.TryGetGroundScarTexture(scarKind);
                if (loaded == null || syncHit == null || !ReferenceEquals(loaded, syncHit))
                {
                    scarProblems.Add($"{scarKind} 贴图解析失败");
                }

                scarRecords.Add(new GroundMarkRecord { Kind = markKind, X = i * 6f, Y = 0f, Radius = 2f });
            }
            Expect(scarProblems.Count == 0,
                $"3 张战痕地面贴图存在且 TryGetGroundScarTexture(\"glazed\"/\"frozen\"/\"meltpit\") 可同步命中（异常：{string.Join("；", scarProblems)}）");

            GroundScarVisuals.SyncRecords(scarRecords);
            bool hasRoot = GroundScarVisuals.Root != null;
            int activeScars = GroundScarVisuals.ActiveCount;
            bool texturesBound = true;
            if (hasRoot)
            {
                MeshRenderer[] mrs = GroundScarVisuals.Root.GetComponentsInChildren<MeshRenderer>(true);
                texturesBound = mrs.Length == 3;
                var mpb = new MaterialPropertyBlock();
                foreach (MeshRenderer mr in mrs)
                {
                    mr.GetPropertyBlock(mpb);
                    Texture t = mpb.GetTexture("_BaseMap");
                    texturesBound &= t != null && mr.GetComponent<Collider>() == null;
                }
            }
            GroundScarVisuals.Clear();
            Expect(hasRoot && activeScars == 3 && texturesBound && GroundScarVisuals.ActiveCount == 0 && GroundScarVisuals.Root == null,
                $"GroundScarVisuals 生成 3 块无碰撞体战痕 Quad 并绑定贴图后 Clear 归零无残留（active={activeScars}, bound={texturesBound}, afterClear={GroundScarVisuals.ActiveCount}）");

            PresentationArt.ReleaseGroundScarTextures();
            Expect(source.ActiveHandleCount == 0, $"释放战痕贴图后 ActiveHandleCount 归零（实际 {source.ActiveHandleCount}）");
            ArtViewFactory.ResetOverrides();

            // 真实 art_content_map.json 可加载且 0 重复
            ArtContentMap realMap = LoadRealMapOrNull();
            Expect(realMap != null && realMap.IsValid && realMap.EntryCount >= 200,
                $"真实 art_content_map.json 可正常加载且 0 重复（valid={realMap?.IsValid}, entries={realMap?.EntryCount ?? 0}, err={realMap?.ErrorReason}）");

            // 验证关开关后 PresentationArt.Undress 仍可安全清理先前装配的实体并归零句柄 + 全平台 VAT 异步加载与恢复静态腿渲染器
            var vatSource = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(vatSource);
            ArtViewFactory.SetContentMap(realMap);
            GameObject toggleTarget = CreateCubeHitbox("test_undress_after_off", new Vector3(3f, 2f, 3f));
            try
            {
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);
                ArtInstanceHandle dressed = ArtViewFactory.DressAsync(toggleTarget, "building", SecondarySampleContentId, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                bool dressedOk = dressed != null && dressed.HasActiveArt && !toggleTarget.GetComponent<MeshRenderer>().enabled;
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, false);
                PresentationArt.Undress(toggleTarget);
                bool cleanedAfterOff = !ArtViewFactory.HasActiveVisual(toggleTarget)
                                       && toggleTarget.GetComponent<MeshRenderer>().enabled
                                       && vatSource.ActiveHandleCount == 0;
                Expect(dressedOk && cleanedAfterOff,
                    $"先开后关 pl.art 后调用 PresentationArt.Undress 仍完整释放句柄并还原渲染器（dressed={dressedOk}, cleaned={cleanedAfterOff}, handles={vatSource.ActiveHandleCount}）");

                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);
                FormalArtRuntimeBridge.Install();
                bool vatPreloaded = FormalArtRuntimeBridge.PreloadLeggedVatAssetsAsync().GetAwaiter().GetResult();
                int handlesWithVat = vatSource.ActiveHandleCount;
                FormalArtRuntimeBridge.ReleaseCachedVatAssets();
                FormalArtRuntimeBridge.Uninstall();
                Expect(vatPreloaded && handlesWithVat == 5 && vatSource.ActiveHandleCount == 0,
                    $"全平台六足 VAT 5 资产（1 网格 + 4 材质）经 IArtAssetSource 加载与归零释放：loaded={vatPreloaded}, peakHandles={handlesWithVat}, afterRelease={vatSource.ActiveHandleCount}");
            }
            finally
            {
                ArtViewFactory.Undress(toggleTarget);
                Object.DestroyImmediate(toggleTarget);
                FormalArtRuntimeBridge.Uninstall();
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 8. 建造位 9-Slice 工程地标（防非正方形拉伸+保留点击 Collider）与缩放/偏航正式环境道具 ──

        private static void CheckBuildSiteAndScaledProps()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap realMap = LoadRealMapOrNull();
            if (realMap == null || !realMap.IsValid)
            {
                Expect(false, "BuildSite/ScaledProps 测试缺少有效 art_content_map.json");
                ArtViewFactory.ResetOverrides();
                return;
            }
            ArtViewFactory.SetContentMap(realMap);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            GameObject sqSite = CreateCubeHitbox("BuildSite_generator_2", new Vector3(3f, 0.2f, 3f));
            sqSite.transform.position = new Vector3(12f, 0.1f, -6f);
            GameObject rectSite = CreateCubeHitbox("BuildSite_rect_5x2", new Vector3(5f, 0.2f, 2f));
            rectSite.transform.position = new Vector3(20f, 0.1f, -6f);
            GameObject beaconPad = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            beaconPad.name = "BeaconSlot_Reserved";
            beaconPad.transform.position = new Vector3(10f, 0.05f, 10f);
            beaconPad.transform.localScale = new Vector3(4f, 0.1f, 4f);
            GameObject wreck = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            wreck.name = "Wreckage_home_valley_wreckage_1";
            wreck.transform.position = new Vector3(-6f, 0.5f, 4f);
            wreck.transform.localScale = new Vector3(2.5f, 0.5f, 2.5f);

            try
            {
                ArtInstanceHandle sqH = ArtViewFactory.DressBuildSiteVisual(sqSite, 3f, 3f);
                ArtInstanceHandle rectH = ArtViewFactory.DressBuildSiteVisual(rectSite, 5f, 2f);

                MeshFilter rectMf = rectH != null ? rectH.GetComponentInChildren<MeshFilter>(true) : null;
                bool rectMeshOk = rectMf != null && rectMf.sharedMesh != null && rectMf.sharedMesh.vertexCount == 16;
                // 验证 9-Slice 左下角格宽度 == 高度（世界空间 1:1，无长宽比拉伸）
                bool cornerNotStretched = false;
                if (rectMeshOk)
                {
                    Vector3[] v = rectMf.sharedMesh.vertices;
                    float cornerW = Mathf.Abs(v[1].x - v[0].x);
                    float cornerD = Mathf.Abs(v[4].z - v[0].z);
                    cornerNotStretched = cornerW > 0.2f && Mathf.Abs(cornerW - cornerD) < 1e-4f;
                }

                BoxCollider siteCol = sqSite.GetComponent<BoxCollider>();
                Physics.SyncTransforms();
                bool decalColliderFree = sqH != null && sqH.GetComponentsInChildren<Collider>(true).Length == 0;
                bool rayHitOk = siteCol != null && siteCol.enabled
                    && siteCol.Raycast(new Ray(new Vector3(12f, 10f, -6f), Vector3.down), out RaycastHit hit, 20f)
                    && hit.collider != null && hit.collider.gameObject.name == "BuildSite_generator_2";
                bool placeholderHidden = !sqSite.GetComponent<MeshRenderer>().enabled;

                Expect(sqH != null && sqH.HasActiveArt && rectMeshOk && cornerNotStretched && decalColliderFree && rayHitOk && placeholderHidden,
                    $"BuildSite 9-Slice 地标校验：16顶无拉伸={cornerNotStretched}、子物体零Collider={decalColliderFree}、射线命中原BoxCollider={rayHitOk}、占位方块隐藏={placeholderHidden}");

                ArtViewFactory.Undress(sqSite);
                ArtViewFactory.Undress(rectSite);
                bool restoredAfterUndress = sqSite.GetComponent<MeshRenderer>().enabled && !ArtViewFactory.HasActiveVisual(sqSite);
                Expect(restoredAfterUndress, $"BuildSite Undress 后原占位渲染器完整恢复且无残留句柄（restored={restoredAfterUndress}）");

                ArtInstanceHandle padH = ArtViewFactory.DressAsync(beaconPad, "env", "env_beacon_pad", ArtAnchorLayout.PropCylinder, visualScale: 2.25f).GetAwaiter().GetResult();
                ArtInstanceHandle wreckH = ArtViewFactory.DressAsync(wreck, "env", "wreckage_home", ArtAnchorLayout.PropCylinder, visualScale: 2.05f, visualYawDeg: 34f).GetAwaiter().GetResult();
                // BeaconSlot_Reserved 原圆柱 y=0.05, sy=0.10（底面在 -0.05m 稳固嵌地），Wreckage 原圆柱 y=0.50, sy=0.50（底面精确 y=0.00m）
                bool padGrounded = padH != null && padH.HasActiveArt && Mathf.Abs(padH.transform.position.y) <= 0.06f && padH.GetComponentsInChildren<Collider>(true).Length == 0;
                bool wreckGrounded = wreckH != null && wreckH.HasActiveArt && Mathf.Abs(wreckH.transform.position.y) <= 0.01f && wreckH.GetComponentsInChildren<Collider>(true).Length == 0;
                bool wreckYawed = wreckH != null && wreckH.HasActiveArt && wreckH.transform.childCount > 0
                    && Mathf.Abs(Mathf.DeltaAngle(wreckH.transform.GetChild(0).localEulerAngles.y, -56f)) < 1f;
                Expect(padGrounded && wreckGrounded && wreckYawed,
                    $"正式环境道具 env_beacon_pad(2.25×嵌地={padGrounded}) 与 wreckage_home(2.05×接地={wreckGrounded}, +34°自然斜停={wreckYawed}) 装配通过");
            }
            finally
            {
                ArtViewFactory.Undress(sqSite);
                ArtViewFactory.Undress(rectSite);
                ArtViewFactory.Undress(beaconPad);
                ArtViewFactory.Undress(wreck);
                Object.DestroyImmediate(sqSite);
                Object.DestroyImmediate(rectSite);
                Object.DestroyImmediate(beaconPad);
                Object.DestroyImmediate(wreck);
                Expect(source.ActiveHandleCount == 0, $"BuildSite/ScaledProps 收尾后 ActiveHandleCount 归零（实际 {source.ActiveHandleCount}）");
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 9. 8 座校准建筑世界包围盒严格落入占地格（容差 <=15%）+ 补登 Boss 入表 ──

        private static readonly (string ContentId, float FootprintW, float FootprintD, bool RequireWiderX)[] CalibratedBuildings =
        {
            ("beacon", 3f, 3f, false),
            ("building_beacon", 3f, 3f, false),
            ("warehouse", 5f, 3f, true),
            ("building_warehouse", 5f, 3f, true),
            ("barrier_t1", 1f, 1f, false),
            ("barrier_t2", 1f, 1f, false),
            ("barrier_t3", 1f, 1f, false),
            ("gate", 1f, 1f, false),
            ("trap_emitter", 1f, 1f, false),
            ("shield_gen", 2f, 2f, false),
        };

        private static void CheckCalibratedBuildingsAndMissingBoss()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "校准建筑测试缺少有效 art_content_map.json");
                ArtViewFactory.ResetOverrides();
                return;
            }
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            // 1) 补登漏网 Boss 入表且可真实加载
            bool hasBossEntry = map.TryGet("bos_pristine_baptistery_requirement_2", out ArtContentMapEntry bossEntry)
                                && bossEntry != null
                                && string.Equals(bossEntry.kind, "boss", StringComparison.Ordinal)
                                && string.Equals(bossEntry.catalogKey, "bos_pristine_baptistery_requirement_2", StringComparison.Ordinal);
            GameObject bossGo = CreateCapsuleHitbox("test_boss_baptistery_req2");
            try
            {
                ArtInstanceHandle bossH = ArtViewFactory.DressAsync(bossGo, "boss", "bos_pristine_baptistery_requirement_2", ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                Expect(hasBossEntry && bossH != null && bossH.HasActiveArt,
                    $"补登 Boss bos_pristine_baptistery_requirement_2 已入表并装配成功（entry={hasBossEntry}, active={bossH?.HasActiveArt ?? false}）");
            }
            finally
            {
                ArtViewFactory.Undress(bossGo);
                Object.DestroyImmediate(bossGo);
            }

            // 2) 8 座校准建筑（含别名）世界包围盒严格落入占地格（容差 <=15%），子部件 localScale == (1,1,1)
            var failures = new List<string>();
            foreach (var (contentId, fw, fd, requireWiderX) in CalibratedBuildings)
            {
                GameObject go = CreateCubeHitbox($"test_calib_{contentId}", new Vector3(fw, 2f, fd));
                go.transform.position = new Vector3(0f, 1f, 0f);
                try
                {
                    ArtInstanceHandle h = ArtViewFactory.DressAsync(go, "building", contentId, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    if (h == null || !h.HasActiveArt)
                    {
                        failures.Add($"{contentId}: 装配失败");
                        continue;
                    }

                    if (!TryComputeWorldMeshBounds(h.transform, out Bounds b))
                    {
                        failures.Add($"{contentId}: 无网格包围盒");
                        continue;
                    }

                    float maxW = fw * 1.15f;
                    float maxD = fd * 1.15f;
                    if (b.size.x > maxW || b.size.z > maxD)
                    {
                        failures.Add($"{contentId}: 包围盒({b.size.x:F2}x{b.size.z:F2})超出占地({fw}x{fd}, +15%上限={maxW:F2}x{maxD:F2})");
                    }
                    if (requireWiderX && (b.size.x <= b.size.z || b.size.x < fw * 0.70f))
                    {
                        failures.Add($"{contentId}: 朝向未校正为 5x3（实测 {b.size.x:F2}x{b.size.z:F2}）");
                    }
                    if (!AllSubPartsUnitScale(h.transform, out string badScale))
                    {
                        failures.Add($"{contentId}: 子部件缩放非1 ({badScale})");
                    }
                }
                finally
                {
                    ArtViewFactory.Undress(go);
                    Object.DestroyImmediate(go);
                }
            }

            Expect(failures.Count == 0 && source.ActiveHandleCount == 0,
                $"8 座校准建筑（含别名共 {CalibratedBuildings.Length} 项）世界包围盒严格落入占地格（容差<=15%）且句柄归零（异常：{string.Join("；", failures)}，handles={source.ActiveHandleCount}）");
            ArtViewFactory.ResetOverrides();
        }

        // ── 10. 施工扁平态 scale.y=0.5 → RefreshAnchorLayout → 完工 scale.y=2.0 无 4 倍拉伸 & 材质完整还原 ──

        private static void CheckConstructionScaleRefreshAndGhostMaterial()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "施工态/材质还原测试缺少有效 art_content_map.json");
                ArtViewFactory.ResetOverrides();
                return;
            }
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            GameObject go = CreateCubeHitbox("Building_generator_construct", new Vector3(3f, 0.5f, 3f));
            go.transform.position = new Vector3(0f, 0.25f, 0f);
            try
            {
                ArtInstanceHandle h = ArtViewFactory.DressAsync(go, "building", "generator", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                Expect(h != null && h.HasActiveArt, "施工态建筑 generator 装配成功");
                if (h == null || !h.HasActiveArt) return;

                bool hasFlatBounds = TryComputeWorldMeshBounds(h.transform, out Bounds flatBounds);
                float flatHeight = flatBounds.size.y;

                // 记录原始 PBR 材质快照
                MeshRenderer[] mrs = h.GetComponentsInChildren<MeshRenderer>(true);
                var origMats = new Material[mrs.Length][];
                for (int i = 0; i < mrs.Length; i++)
                {
                    Material[] sm = mrs[i].sharedMaterials;
                    origMats[i] = new Material[sm.Length];
                    Array.Copy(sm, origMats[i], sm.Length);
                }

                // 切施工半透明蓝青虚影材质
                var ghostRec = new BuildingRecord
                {
                    BuildingId = "home_valley:generator_construct",
                    BuildingTypeId = "generator",
                    ConstructionState = BuildingConstructionState.Building,
                    PowerState = BuildingPowerState.Powered,
                };
                BuildingArtStateHelper.ApplyBuildingState(go, ghostRec, isGhost: true, ghostFraction: 0.35f);

                bool allSwitchedToSharedGhost = mrs.Length > 0;
                Material sharedGhostRef = null;
                for (int i = 0; i < mrs.Length; i++)
                {
                    Material[] cur = mrs[i].sharedMaterials;
                    for (int m = 0; m < cur.Length; m++)
                    {
                        if (cur[m] == null || cur[m].name != "PL_BuildingConstructionGhost")
                        {
                            allSwitchedToSharedGhost = false;
                        }
                        if (sharedGhostRef == null) sharedGhostRef = cur[m];
                        else if (!ReferenceEquals(sharedGhostRef, cur[m])) allSwitchedToSharedGhost = false;
                    }
                    if (mrs[i].shadowCastingMode != ShadowCastingMode.Off)
                    {
                        allSwitchedToSharedGhost = false;
                    }
                }
                Expect(allSwitchedToSharedGhost, $"施工态全部 {mrs.Length} 个 MeshRenderer 切换同一共享蓝青虚影材质且关闭阴影投射（零材质克隆）");

                // 切换至完工 scale.y=2.0 并调用 RefreshAnchorLayout + Operational 状态还原
                go.transform.localScale = new Vector3(3f, 2.0f, 3f);
                go.transform.position = new Vector3(0f, 1.0f, 0f);
                ArtViewFactory.RefreshAnchorLayout(go);

                var opRec = new BuildingRecord
                {
                    BuildingId = "home_valley:generator_construct",
                    BuildingTypeId = "generator",
                    ConstructionState = BuildingConstructionState.Operational,
                    PowerState = BuildingPowerState.Powered,
                };
                BuildingArtStateHelper.ApplyBuildingState(go, opRec, isGhost: false, ghostFraction: 1f);

                bool hasOpBounds = TryComputeWorldMeshBounds(h.transform, out Bounds opBounds);
                float opHeight = opBounds.size.y;
                float relErr = flatHeight > 0.01f ? Mathf.Abs(opHeight - flatHeight) / flatHeight : 1f;

                bool allPbrRestored = mrs.Length > 0;
                for (int i = 0; i < mrs.Length; i++)
                {
                    Material[] cur = mrs[i].sharedMaterials;
                    if (cur.Length != origMats[i].Length)
                    {
                        allPbrRestored = false;
                        break;
                    }
                    for (int m = 0; m < cur.Length; m++)
                    {
                        if (!ReferenceEquals(cur[m], origMats[i][m]))
                        {
                            allPbrRestored = false;
                            break;
                        }
                    }
                }
                bool unitScaleOk = AllSubPartsUnitScale(h.transform, out string badScale);

                // 额外验证极扁靶场 scale.y=0.15f 经 RefreshAnchorLayout 后同样无压扁/拉伸
                go.transform.localScale = new Vector3(8f, 0.15f, 8f);
                go.transform.position = new Vector3(0f, 0.075f, 0f);
                ArtViewFactory.RefreshAnchorLayout(go);
                TryComputeWorldMeshBounds(h.transform, out Bounds rangeBounds);
                float rangeErr = flatHeight > 0.01f ? Mathf.Abs(rangeBounds.size.y - flatHeight) / flatHeight : 1f;

                Expect(hasFlatBounds && hasOpBounds && relErr < 0.01f && rangeErr < 0.01f && allPbrRestored && unitScaleOk,
                    $"施工 scale.y=0.5 → 完工 scale.y=2.0（及靶场 0.15）世界高度无拉伸（flat={flatHeight:F3}m, op={opHeight:F3}m, err={relErr:P2}, rangeErr={rangeErr:P2}）、原 PBR 材质完整还原={allPbrRestored}、子部件缩放全1={unitScaleOk}{(badScale != null ? " " + badScale : "")}");
            }
            finally
            {
                BuildingArtStateHelper.Reset();
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
                Expect(source.ActiveHandleCount == 0, $"施工态与材质还原测试收尾后 ActiveHandleCount 归零（实际 {source.ActiveHandleCount}）");
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 11. 防御炮塔（轻/重）地面单底座 + 武器头精准落座顶面（约 0.60m / 0.82m）──

        private static void CheckDefenseTurretSingleBaseAndSeating()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "防御炮塔落座测试缺少有效 art_content_map.json");
                ArtViewFactory.ResetOverrides();
                return;
            }
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            var specs = new[]
            {
                (Name: "light", BuildingType: "turret_light", BaseAsset: PresentationArt.TurretLightAssetId, WeaponId: "comp_gun", IsHeavy: false, ExpectedY: 0.60f, Footprint: 2f),
                (Name: "heavy", BuildingType: "turret_heavy", BaseAsset: PresentationArt.TurretHeavyAssetId, WeaponId: "comp_cannon", IsHeavy: true, ExpectedY: 0.82f, Footprint: 3f),
            };

            var problems = new List<string>();
            foreach (var s in specs)
            {
                GameObject baseGo = CreateCubeHitbox($"Building_{s.BuildingType}", new Vector3(s.Footprint, 2f, s.Footprint));
                baseGo.transform.position = new Vector3(0f, 1f, 0f);
                GameObject headRoot = new GameObject($"TurretHead_{s.Name}");
                headRoot.transform.position = new Vector3(0f, 1.7f, 0f);
                GameObject dome = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                dome.name = "Dome[placeholder]";
                dome.transform.SetParent(headRoot.transform, false);
                GameObject barrel = GameObject.CreatePrimitive(PrimitiveType.Cube);
                barrel.name = "Barrel[placeholder]";
                barrel.transform.SetParent(headRoot.transform, false);
                try
                {
                    ArtInstanceHandle baseH = ArtViewFactory.DressAsync(baseGo, "building", s.BuildingType, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    if (baseH == null || !baseH.HasActiveArt || baseH.AssetId != s.BaseAsset)
                    {
                        problems.Add($"{s.Name}: 地面底座异常({baseH?.AssetId})");
                    }

                    PresentationArt.DressTurret(headRoot, $"t_{s.Name}", s.WeaponId, s.IsHeavy);
                    bool hasHead = ArtViewFactory.TryGetHandle(headRoot, out ArtInstanceHandle headH) && headH != null && headH.HasActiveArt;
                    if (!hasHead)
                    {
                        problems.Add($"{s.Name}: 炮塔武器头未装配");
                        continue;
                    }

                    bool isDoubleBase = headH.AssetId == PresentationArt.TurretLightAssetId || headH.AssetId == PresentationArt.TurretHeavyAssetId;
                    float anchorY = headH.transform.position.y;
                    if (isDoubleBase)
                    {
                        problems.Add($"{s.Name}: 出现双底座({headH.AssetId})");
                    }
                    if (Mathf.Abs(anchorY - s.ExpectedY) > 0.02f)
                    {
                        problems.Add($"{s.Name}: 武器头锚点高度 {anchorY:F3}m 偏离目标 {s.ExpectedY:F2}m");
                    }
                    if (dome.GetComponent<Renderer>().enabled || barrel.GetComponent<Renderer>().enabled)
                    {
                        problems.Add($"{s.Name}: 占位 Dome/Barrel 未隐藏");
                    }
                    if (!AllSubPartsUnitScale(headH.transform, out string badScale))
                    {
                        problems.Add($"{s.Name}: 武器头子部件缩放非1 ({badScale})");
                    }

                    // 空武器槽不得叠放第二个底座
                    PresentationArt.DressTurret(headRoot, $"t_{s.Name}", null, s.IsHeavy);
                    if (ArtViewFactory.HasActiveVisual(headRoot))
                    {
                        problems.Add($"{s.Name}: 空武器槽后仍残留炮头视觉");
                    }
                }
                finally
                {
                    ArtViewFactory.Undress(headRoot);
                    ArtViewFactory.Undress(baseGo);
                    Object.DestroyImmediate(headRoot);
                    Object.DestroyImmediate(baseGo);
                }
            }

            Expect(problems.Count == 0 && source.ActiveHandleCount == 0,
                $"轻/重防御炮塔单底座 + 武器头精准落座（0.60m / 0.82m）且零双底座、零占位残留（异常：{string.Join("；", problems)}，handles={source.ActiveHandleCount}）");
            ArtViewFactory.ResetOverrides();
        }

        // ── 12. CombatFormModule 跳过已装真 3D 模型的战斗单位（0 叠影）+ 突袭敌军托管清理 ──

        private static void CheckCombatFormSkipsDressedUnits()
        {
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "CombatFormModule 跳叠影测试缺少有效 art_content_map.json");
                return;
            }

            var artMod = new PresentationArtModule();
            var cmbMod = new CombatFormModule();
            bool checkedInWorld = false;
            bool dressedSkipped = false;
            bool undressedKept = false;
            bool raidDressedOk = false;
            bool cleanedAfterDisable = false;
            string detail = string.Empty;

            try
            {
                ArtViewFactory.SetAssetSource(source);
                ArtViewFactory.SetContentMap(map);

                PresentationSimHash.Run(
                    seed: 202609,
                    steps: 2,
                    featuresOn: true,
                    modules: new IPresentationModule[] { artMod, cmbMod },
                    inWorld: () =>
                    {
                        checkedInWorld = true;
                        CombatSite site = CombatSites.Get(WorldView.ObservedSiteId);
                        if (site == null || site.IsDisposed || site.Kernel == null)
                        {
                            detail = "未获取到观察地点 CombatSite";
                            return;
                        }

                        site.FrameRender(null, 0f);
                        if (site.Renderer != null)
                        {
                            site.Renderer.Hologram = false;
                        }

                        // 1) 生成一个突袭敌军（由 RaidEnemyArtPresenter 自动装配正式 3D 模型）
                        int raidUnitId = site.Kernel.Spawn(new CombatSpawn
                        {
                            Kind = CombatUnitKind.Enemy,
                            Faction = CombatFaction.Hostile,
                            Behavior = CombatBehavior.Raider,
                            Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                            Position = new double2(12.0, 12.0),
                            Home = new double2(0.0, 0.0),
                            Radius = 0.7f,
                            Speed = 0f,
                            Health = 100f,
                            MaxHealth = 100f,
                            Weapon = CombatConst.None,
                            BehaviorProfile = CombatConst.None,
                        });

                        // 2) 生成一个无正式 3D 绑定的结构目标（应保留在 CombatFormRenderer 桶内）
                        int undressedUnitId = site.Kernel.Spawn(new CombatSpawn
                        {
                            Kind = CombatUnitKind.Structure,
                            Faction = CombatFaction.Hostile,
                            Behavior = CombatBehavior.HoldFire,
                            Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                            Position = new double2(24.0, 12.0),
                            Home = new double2(24.0, 12.0),
                            Radius = 1.0f,
                            Speed = 0f,
                            Health = 100f,
                            MaxHealth = 100f,
                            Weapon = CombatConst.None,
                            BehaviorProfile = CombatConst.None,
                        });

                        // 推进 1 步刷新 Revision 并触发 CombatFormModule.Tick
                        site.Kernel.Step(1f / 20f, site.Kernel.Time + 1.0 / 20.0);
                        var frame = new PresentationFrame(1f / 60f, 1f / 60f, site.Kernel.Time, 1L, 0f, false, true, WorldView.ObservedSiteId, null);
                        cmbMod.Tick(in frame);

                        raidDressedOk = RaidEnemyArtPresenter.ActiveCount >= 1 && RaidEnemyArtPresenter.DressedCount >= 1;

                        bool raidInLowPoly = false;
                        bool undressedInLowPoly = false;
                        bool anyDressedInLowPoly = false;
                        PresentationCombatBridge.TryGetObservedCombatView(out ObservedCombatView obs);
                        int instCount = cmbMod.Renderer != null ? cmbMod.Renderer.InstanceCount : 0;
                        for (int i = 0; i < instCount; i++)
                        {
                            if (!cmbMod.Renderer.TryGetInstance(i, out FormInstance fi)) continue;
                            if (fi.UnitId == raidUnitId) raidInLowPoly = true;
                            if (fi.UnitId == undressedUnitId) undressedInLowPoly = true;
                            if (obs.TryGetBoundView(fi.UnitId, out Transform bv) && bv != null && PresentationArt.HasActiveVisual(bv.gameObject))
                            {
                                anyDressedInLowPoly = true;
                            }
                        }

                        dressedSkipped = !raidInLowPoly && !anyDressedInLowPoly;
                        undressedKept = undressedInLowPoly;
                        detail = $"raidId={raidUnitId}, raidActive={RaidEnemyArtPresenter.ActiveCount}, raidDressed={RaidEnemyArtPresenter.DressedCount}, lowPolyCount={instCount}, raidInLowPoly={raidInLowPoly}, anyDressedInLowPoly={anyDressedInLowPoly}, undressedInLowPoly={undressedInLowPoly}";
                    });

                cleanedAfterDisable = RaidEnemyArtPresenter.ActiveCount == 0 && !CombatRenderer.PresentationHideUnits;
            }
            finally
            {
                RaidEnemyArtPresenter.Clear();
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
            }

            Expect(checkedInWorld && raidDressedOk && dressedSkipped && undressedKept && cleanedAfterDisable && source.ActiveHandleCount == 0,
                $"CombatFormModule 跳过已装真 3D 模型的战斗单位（0 叠影）且保留未装真模单位、退出归零（{detail}, cleaned={cleanedAfterDisable}, handles={source.ActiveHandleCount}）");
        }

        // ── 13. LogisticsArtOverlay 加载全部 11 种物流模型、构建渲染桶、关闭复位 SkipCells 与句柄归零 ──

        private static void CheckLogisticsArtOverlayAll11Kinds()
        {
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "LogisticsArtOverlay 测试缺少有效 art_content_map.json");
                ArtViewFactory.ResetOverrides();
                return;
            }
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            var overlay = new LogisticsArtOverlay();
            BeltKernel beltKernel = null;
            try
            {
                overlay.OnEnable();
                overlay.LoadAllAsync().GetAwaiter().GetResult();

                bool allLoaded = overlay.LoadedKindCount == LogisticsArtOverlay.KindCount
                                 && overlay.AllKindsLoaded
                                 && overlay.AllBeltsLoaded
                                 && overlay.AllPipesLoaded
                                 && source.ActiveHandleCount == LogisticsArtOverlay.KindCount;
                Expect(allLoaded,
                    $"LogisticsArtOverlay 完整加载全部 {LogisticsArtOverlay.KindCount} 种物流 3D 模型（loaded={overlay.LoadedKindCount}, belts={overlay.LoadedBeltKindCount}, pipes={overlay.LoadedPipeKindCount}, handles={source.ActiveHandleCount}）");

                // 构造覆盖全部 11 种物流模型的真实内核测试数据
                beltKernel = new BeltKernel(BeltConfig.Default, 64);
                beltKernel.AddCell(0, 0, BeltDir.East, 0); // belt_t1
                beltKernel.AddCell(0, 2, BeltDir.East, 1); // belt_t2
                beltKernel.AddCell(0, 4, BeltDir.East, 2); // belt_t3
                beltKernel.AddCell(5, 0, BeltDir.North, 0);
                beltKernel.AddCell(5, 1, BeltDir.East, 0); // belt_corner ({S, E})
                beltKernel.AddNode(8, 0, BeltDir.East, 0, BeltNodeKind.Splitter);
                beltKernel.AddNode(10, 0, BeltDir.East, 0, BeltNodeKind.Merger);
                beltKernel.AddUnderground(12, 0, BeltDir.East, 0, 3); // underground_in + underground_out

                var pipeKernel = new PipeKernel(PipeConfig.Default);
                pipeKernel.Place(0, 8, PipePieceKind.Pipe, 0, 1, 0);
                pipeKernel.Place(1, 8, PipePieceKind.Pump, 0, 1, 1);
                pipeKernel.Place(2, 8, PipePieceKind.Valve, 0, 1, 0);
                pipeKernel.Place(3, 8, PipePieceKind.Pipe, 0, 1, 0);
                pipeKernel.Place(4, 8, PipePieceKind.Tank, 0, 0, 0); // PipeTank (bld_player_tank_base)

                overlay.SyncNow(beltKernel, pipeKernel, 1f, 1f);

                var emptyKinds = new List<string>();
                for (int k = 0; k < LogisticsArtOverlay.KindCount; k++)
                {
                    if (overlay.GetBucketCount(k) <= 0)
                    {
                        emptyKinds.Add(LogisticsArtOverlay.GetContentId(k));
                    }
                }
                Expect(LogisticsArtOverlay.KindCount == 12
                       && emptyKinds.Count == 0
                       && overlay.GetBucketCount((int)LogisticsArtOverlay.LogisticsKind.PipeTank) == 1
                       && overlay.ActiveBeltInstanceCount >= 8
                       && overlay.ActivePipeInstanceCount >= 4,
                    $"全部 {LogisticsArtOverlay.KindCount} 种物流渲染桶（含 PipeTank/tank）均有实例（beltInst={overlay.ActiveBeltInstanceCount}, pipeInst={overlay.ActivePipeInstanceCount}, tank={overlay.GetBucketCount((int)LogisticsArtOverlay.LogisticsKind.PipeTank)}, 空桶：{string.Join(",", emptyKinds)}）");

                // 模拟 BeltRenderer / PipeRenderer SkipCells 开关置位后 OnDisable 复位
                var dummyBeltRenderer = new BeltRenderer { SkipCells = true };
                var dummyPipeRenderer = new PipeRenderer { SkipCells = true };
                try
                {
                    overlay.OnDisable();
                    bool disabledClean = !overlay.SkipCellsActive
                                         && !overlay.BeltSkipCellsActive
                                         && !overlay.PipeSkipCellsActive
                                         && overlay.LoadedKindCount == 0
                                         && source.ActiveHandleCount == 0;
                    dummyBeltRenderer.SkipCells = false;
                    dummyPipeRenderer.SkipCells = false;
                    Expect(disabledClean,
                        $"LogisticsArtOverlay 关闭后 SkipCells == false 且句柄归零（skip={overlay.SkipCellsActive}, loaded={overlay.LoadedKindCount}, handles={source.ActiveHandleCount}）");
                }
                finally
                {
                    dummyBeltRenderer.Dispose();
                    dummyPipeRenderer.Dispose();
                }
            }
            finally
            {
                overlay.OnDisable();
                beltKernel?.Dispose();
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 14. art_mount_data.json 存在且解析有效，含真实 skt_muzzle*，且 TryGetMuzzleWorldPosition 可解析 ──

        private static void CheckArtMountDataAndMuzzleResolve()
        {
            const string mountPath = "Assets/GameRes/Raw/Configs/ArtBinding/art_mount_data.json";
            bool fileExists = File.Exists(mountPath);
            ArtMountData mountData = fileExists ? ArtMountData.LoadFromFileOrNull(mountPath) : null;

            int muzzleEntries = 0;
            if (mountData?.entries != null)
            {
                for (int i = 0; i < mountData.entries.Length; i++)
                {
                    ArtMountEntry e = mountData.entries[i];
                    if (e?.sockets == null) continue;
                    for (int s = 0; s < e.sockets.Length; s++)
                    {
                        if (e.sockets[s] != null && e.sockets[s].StartsWith("skt_muzzle", StringComparison.OrdinalIgnoreCase))
                        {
                            muzzleEntries++;
                            break;
                        }
                    }
                }
            }

            Expect(fileExists && mountData != null && mountData.version >= 1 && mountData.entries != null && mountData.entries.Length >= 200 && muzzleEntries >= 20,
                $"art_mount_data.json 存在且 ArtMountData.TryLoadFromJson 解析有效（entries={mountData?.entries?.Length ?? 0}, 含 skt_muzzle* 条目={muzzleEntries}）");

            // 实测 TryGetMuzzleWorldPosition（含实时挂点与 art_mount_data 回退）
            var source = new EditorArtAssetSource();
            ArtViewFactory.SetAssetSource(source);
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                ArtViewFactory.ResetOverrides();
                return;
            }
            ArtViewFactory.SetContentMap(map);
            if (fileExists)
            {
                ArtViewFactory.SetMountDataJson(File.ReadAllText(mountPath));
            }
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            GameObject unitGo = CreateCapsuleHitbox("test_muzzle_unit");
            unitGo.transform.position = new Vector3(6f, 1f, 4f);
            try
            {
                ArtInstanceHandle h = ArtViewFactory.DressAsync(unitGo, "machine", "chassis_wheel", ArtAnchorLayout.UnitCapsule, weaponContentId: "comp_gun").GetAwaiter().GetResult();
                Vector3 muzzlePos = Vector3.zero;
                bool hitMuzzle = h != null && h.HasActiveArt && ArtViewFactory.TryGetMuzzleWorldPosition(unitGo, out muzzlePos);
                float dist = hitMuzzle ? Vector3.Distance(muzzlePos, unitGo.transform.position) : 999f;
                Expect(hitMuzzle && dist < 4f && muzzlePos.y > 0.1f,
                    $"ArtViewFactory.TryGetMuzzleWorldPosition 返回真实枪口世界坐标（hit={hitMuzzle}, pos={muzzlePos}, dist={dist:F2}m）");
            }
            finally
            {
                ArtViewFactory.Undress(unitGo);
                Object.DestroyImmediate(unitGo);
                Expect(source.ActiveHandleCount == 0, $"枪口挂点测试收尾后 ActiveHandleCount 归零（实际 {source.ActiveHandleCount}）");
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 15. 主编辑器 / DX11 离屏实机视觉验收拍图（不进 Run()，无 [MenuItem]，不改当前打开的场景）──

        public static string CaptureAcceptanceShots(string outDir = null)
        {
            if (string.IsNullOrEmpty(outDir))
            {
                outDir = "C:/Users/wb143/.gemini/antigravity/brain/099e324b-39fd-4079-94c0-a64a12397de8";
            }
            Directory.CreateDirectory(outDir);

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                throw new InvalidOperationException("CaptureAcceptanceShots requires a GPU graphics device.");
            }

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedArt = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                throw new InvalidOperationException("art_content_map.json invalid or missing.");
            }

            var reportLines = new List<string>();
            try
            {
                ArtViewFactory.SetAssetSource(source);
                ArtViewFactory.SetContentMap(map);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

                reportLines.Add(CaptureShot1CalibratedBuildings(outDir));
                reportLines.Add(CaptureShot2ConstructionGhostToPbr(outDir));
                reportLines.Add(CaptureShot3TurretSingleBase(outDir));
                reportLines.Add(CaptureShot4Logistics11Models(outDir));
                reportLines.Add(CaptureShot5CombatUnitsZeroOverlap(outDir));
            }
            finally
            {
                BuildingArtStateHelper.Reset();
                BuildGhostArtPreview.ReleaseSharedMaterials();
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, savedArt);
            }

            string summary = string.Join("\n", reportLines) + $"\nRemainingHandles={source.ActiveHandleCount}";
            Debug.Log("[ArtResolveValidate.CaptureAcceptanceShots]\n" + summary);
            return summary;
        }

        private static string CaptureShot1CalibratedBuildings(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_01_calibrated_buildings.png", new Vector3(0f, 16f, -15f), new Vector3(0f, 0.5f, 0f), 9.0f, (scene, created) =>
            {
                var layout = new (string Id, Vector3 Pos, float W, float D)[]
                {
                    ("beacon", new Vector3(-7.5f, 0f, 2.5f), 3f, 3f),
                    ("warehouse", new Vector3(0f, 0f, 2.5f), 5f, 3f),
                    ("shield_gen", new Vector3(6.5f, 0f, 2.5f), 2f, 2f),
                    ("barrier_t1", new Vector3(-5.0f, 0f, -2.5f), 1f, 1f),
                    ("barrier_t2", new Vector3(-4.0f, 0f, -2.5f), 1f, 1f),
                    ("barrier_t3", new Vector3(-3.0f, 0f, -2.5f), 1f, 1f),
                    ("barrier_t1", new Vector3(-2.0f, 0f, -2.5f), 1f, 1f),
                    ("gate", new Vector3(-0.5f, 0f, -2.5f), 1f, 1f),
                    ("barrier_t2", new Vector3(1.0f, 0f, -2.5f), 1f, 1f),
                    ("trap_emitter", new Vector3(3.5f, 0f, -2.5f), 1f, 1f),
                };

                foreach (var item in layout)
                {
                    // 绘制精确占地格底垫（亮青边框）用于直观看边界吻合度
                    GameObject pad = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, $"Pad_{item.Id}",
                        new Vector3(item.Pos.x, 0.02f, item.Pos.z), new Vector3(item.W, 0.04f, item.D), new Color(0.18f, 0.42f, 0.52f));
                    Object.DestroyImmediate(pad.GetComponent<Collider>());

                    GameObject bld = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, $"Bld_{item.Id}",
                        new Vector3(item.Pos.x, 1f, item.Pos.z), new Vector3(item.W, 2f, item.D), Color.gray);
                    ArtViewFactory.DressAsync(bld, "building", item.Id, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                }
            });
        }

        private static string CaptureShot2ConstructionGhostToPbr(string outDir)
        {
            BuildGhostArtPreview legalGhost = null;
            BuildGhostArtPreview illegalGhost = null;
            try
            {
                return RenderPreviewShot(outDir, "verify_02_construction_ghost_to_pbr.png", new Vector3(0f, 11f, -13f), new Vector3(0f, 1.0f, 0f), 6.8f, (scene, created) =>
                {
                    // 左：施工扁平态 scale.y=0.5 + 35% 蓝青虚影
                    GameObject b1 = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Building_gen_ghost35",
                        new Vector3(-5.5f, 0.25f, 1.5f), new Vector3(3f, 0.5f, 3f), Color.gray);
                    ArtViewFactory.DressAsync(b1, "building", "generator", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    BuildingArtStateHelper.ApplyBuildingState(b1, new BuildingRecord { BuildingId = "g1", BuildingTypeId = "generator", ConstructionState = BuildingConstructionState.Building }, true, 0.35f);

                    // 中：施工进度 85% scale.y=1.6 + 蓝青虚影
                    GameObject b2 = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Building_gen_ghost85",
                        new Vector3(0f, 0.8f, 1.5f), new Vector3(3f, 1.6f, 3f), Color.gray);
                    ArtViewFactory.DressAsync(b2, "building", "generator", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    BuildingArtStateHelper.ApplyBuildingState(b2, new BuildingRecord { BuildingId = "g2", BuildingTypeId = "generator", ConstructionState = BuildingConstructionState.Building }, true, 0.85f);

                    // 右：先按 scale.y=0.5 装配施工虚影，再切 scale.y=2.0 + RefreshAnchorLayout + Operational 还原原始 PBR
                    GameObject b3 = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Building_gen_done",
                        new Vector3(5.5f, 0.25f, 1.5f), new Vector3(3f, 0.5f, 3f), Color.gray);
                    ArtViewFactory.DressAsync(b3, "building", "generator", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    BuildingArtStateHelper.ApplyBuildingState(b3, new BuildingRecord { BuildingId = "g3", BuildingTypeId = "generator", ConstructionState = BuildingConstructionState.Building }, true, 0.25f);
                    b3.transform.localScale = new Vector3(3f, 2.0f, 3f);
                    b3.transform.position = new Vector3(5.5f, 1.0f, 1.5f);
                    ArtViewFactory.RefreshAnchorLayout(b3);
                    BuildingArtStateHelper.ApplyBuildingState(b3, new BuildingRecord { BuildingId = "g3", BuildingTypeId = "generator", ConstructionState = BuildingConstructionState.Operational, PowerState = BuildingPowerState.Powered }, false, 1f);

                    // 前排：建造放置 3D 半透明绿/红预览虚影
                    var ghostParent = new GameObject("GhostPreviewParent");
                    SceneManager.MoveGameObjectToScene(ghostParent, scene);
                    created.Add(ghostParent);

                    legalGhost = new BuildGhostArtPreview();
                    var legalRes = new GridPlacementResult { TypeId = "shield_gen", Pivot = new GridCell(-4, -4), Rotation = 0 };
                    legalGhost.UpdatePreview(ghostParent.transform, legalRes);
                    illegalGhost = new BuildGhostArtPreview();
                    var illegalRes = new GridPlacementResult { TypeId = "shield_gen", Pivot = new GridCell(2, -4), Rotation = 0 };
                    illegalRes.Reasons.Add(default);
                    illegalGhost.UpdatePreview(ghostParent.transform, illegalRes);
                });
            }
            finally
            {
                legalGhost?.Dispose();
                illegalGhost?.Dispose();
                BuildingArtStateHelper.Reset();
            }
        }

        private static string CaptureShot3TurretSingleBase(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_03_turret_single_base.png", new Vector3(0f, 3.6f, -7.2f), new Vector3(0f, 0.9f, 0f), 3.6f, (scene, created) =>
            {
                // 轻炮塔（左）：单地面底座 + comp_gun 精准落座 0.60m
                GameObject lightBase = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Building_turret_light",
                    new Vector3(-2.6f, 1f, 0f), new Vector3(2f, 2f, 2f), Color.gray);
                ArtViewFactory.DressAsync(lightBase, "building", "turret_light", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();

                var lightHead = new GameObject("TurretHead_light");
                SceneManager.MoveGameObjectToScene(lightHead, scene);
                lightHead.transform.position = new Vector3(-2.6f, 1.7f, 0f);
                lightHead.transform.rotation = Quaternion.Euler(0f, 30f, 0f);
                created.Add(lightHead);
                PresentationArt.DressTurret(lightHead, "t_l", "comp_gun", false);

                // 重炮塔（右）：单地面底座 + comp_cannon 精准落座 0.82m
                GameObject heavyBase = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Building_turret_heavy",
                    new Vector3(2.6f, 1f, 0f), new Vector3(3f, 2f, 3f), Color.gray);
                ArtViewFactory.DressAsync(heavyBase, "building", "turret_heavy", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();

                var heavyHead = new GameObject("TurretHead_heavy");
                SceneManager.MoveGameObjectToScene(heavyHead, scene);
                heavyHead.transform.position = new Vector3(2.6f, 1.7f, 0f);
                heavyHead.transform.rotation = Quaternion.Euler(0f, -25f, 0f);
                created.Add(heavyHead);
                PresentationArt.DressTurret(heavyHead, "t_h", "comp_cannon", true);
            });
        }

        private static string CaptureShot4Logistics11Models(string outDir)
        {
            var overlay = new LogisticsArtOverlay();
            BeltKernel beltKernel = null;
            try
            {
                return RenderPreviewShot(outDir, "verify_04_logistics_11_models.png", new Vector3(4.5f, 11f, -9.5f), new Vector3(4.5f, 0.3f, 2.0f), 6.2f, (scene, created) =>
                {
                    overlay.OnEnable();
                    overlay.LoadAllAsync().GetAwaiter().GetResult();

                    // 实例化 11 种物流模型阵型（直观展示全部 11 种 3D 模型及拐角衔接）
                    var directFormation = new (string ContentId, Vector3 Pos, float Yaw)[]
                    {
                        ("belt_t1", new Vector3(0f, 0f, 0f), 90f),
                        ("belt_t1", new Vector3(1f, 0f, 0f), 90f),
                        ("belt_corner", new Vector3(2f, 0f, 0f), 90f),   // W -> N
                        ("belt_t2", new Vector3(2f, 0f, 1f), 0f),
                        ("belt_corner", new Vector3(2f, 0f, 2f), 270f),  // S -> E
                        ("belt_t3", new Vector3(3f, 0f, 2f), 90f),
                        ("splitter", new Vector3(5f, 0f, 2f), 90f),
                        ("merger", new Vector3(7f, 0f, 2f), 90f),
                        ("underground_in", new Vector3(5f, 0f, 0f), 90f),
                        ("underground_out", new Vector3(8f, 0f, 0f), 90f),
                        ("pipe", new Vector3(0f, 0f, 4f), 90f),
                        ("pipe", new Vector3(1f, 0f, 4f), 90f),
                        ("pump", new Vector3(2f, 0f, 4f), 90f),
                        ("pipe", new Vector3(3f, 0f, 4f), 90f),
                        ("valve", new Vector3(4f, 0f, 4f), 90f),
                        ("pipe", new Vector3(5f, 0f, 4f), 90f),
                        ("pipe", new Vector3(6f, 0f, 4f), 90f),
                    };

                    foreach (var item in directFormation)
                    {
                        GameObject host = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, $"Log_{item.ContentId}",
                            new Vector3(item.Pos.x, 0.5f, item.Pos.z), Vector3.one, Color.gray);
                        ArtViewFactory.DressAsync(host, "logistics", item.ContentId, ArtAnchorLayout.BuildingCube, visualYawDeg: item.Yaw).GetAwaiter().GetResult();
                    }

                    // 同时同步真实 LogisticsArtOverlay 验证 11 桶全满
                    beltKernel = new BeltKernel(BeltConfig.Default, 64);
                    beltKernel.AddCell(0, 0, BeltDir.East, 0);
                    beltKernel.AddCell(0, 2, BeltDir.East, 1);
                    beltKernel.AddCell(0, 4, BeltDir.East, 2);
                    beltKernel.AddCell(2, 0, BeltDir.North, 0);
                    beltKernel.AddCell(2, 1, BeltDir.East, 0);
                    beltKernel.AddNode(4, 0, BeltDir.East, 0, BeltNodeKind.Splitter);
                    beltKernel.AddNode(6, 0, BeltDir.East, 0, BeltNodeKind.Merger);
                    beltKernel.AddUnderground(8, 0, BeltDir.East, 0, 3);
                    var pipeKernel = new PipeKernel(PipeConfig.Default);
                    pipeKernel.Place(0, 6, PipePieceKind.Pipe, 0, 1, 0);
                    pipeKernel.Place(1, 6, PipePieceKind.Pump, 0, 1, 1);
                    pipeKernel.Place(2, 6, PipePieceKind.Valve, 0, 1, 0);
                    overlay.SyncNow(beltKernel, pipeKernel, 1f, 1f);
                });
            }
            finally
            {
                overlay.OnDisable();
                beltKernel?.Dispose();
            }
        }

        private static string CaptureShot5CombatUnitsZeroOverlap(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_05_combat_units_zero_overlap.png", new Vector3(0f, 8.5f, -11.5f), new Vector3(0f, 0.8f, 0f), 5.8f, (scene, created) =>
            {
                // 前排己方机甲（含选中高亮光圈演示），无亮青简模叠影
                var allies = new (string Chassis, string Weapon, Vector3 Pos, bool Selected)[]
                {
                    ("chassis_wheel", "comp_gun", new Vector3(-4.2f, 1f, -2.0f), true),
                    ("chassis_track", "comp_cannon", new Vector3(0f, 1f, -2.0f), false),
                    ("chassis_legged", "comp_beam", new Vector3(4.2f, 1f, -2.0f), false),
                };
                foreach (var a in allies)
                {
                    GameObject go = CreatePreviewPrimitive(scene, created, PrimitiveType.Capsule, $"Ally_{a.Chassis}", a.Pos, Vector3.one, new Color(0.25f, 0.85f, 0.95f));
                    MachineView mv = go.AddComponent<MachineView>();
                    mv.Initialize(go.GetComponent<MeshRenderer>(), new Color(0.25f, 0.85f, 0.95f));
                    ArtViewFactory.DressAsync(go, "machine", a.Chassis, ArtAnchorLayout.UnitCapsule, weaponContentId: a.Weapon).GetAwaiter().GetResult();
                    if (a.Selected)
                    {
                        mv.SetSelected(true);
                    }
                }

                // 后排敌方真 3D 单位（含突袭敌军映射样本），无亮橙简模叠影
                var enemies = new (string Id, Vector3 Pos)[]
                {
                    ("enemy_strider", new Vector3(-4.2f, 1f, 2.5f)),
                    ("enemy_scout", new Vector3(0f, 1f, 2.5f)),
                    ("enemy_siege_heavy", new Vector3(4.2f, 1f, 2.5f)),
                };
                foreach (var e in enemies)
                {
                    GameObject go = CreatePreviewPrimitive(scene, created, PrimitiveType.Capsule, $"Enemy_{e.Id}", e.Pos, Vector3.one, new Color(0.98f, 0.45f, 0.18f));
                    go.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
                    ArtViewFactory.DressAsync(go, "enemy", e.Id, ArtAnchorLayout.UnitCapsule).GetAwaiter().GetResult();
                }
            });
        }

        private static string RenderPreviewShot(
            string outDir,
            string fileName,
            Vector3 camPos,
            Vector3 lookAt,
            float orthoSize,
            Action<Scene, List<GameObject>> populate)
        {
            const int width = 1280;
            const int height = 720;
            Scene previewScene = EditorSceneManager.NewPreviewScene();
            var created = new List<GameObject>();
            RenderTexture rt = null;
            Texture2D tex = null;
            try
            {
                var sunGo = new GameObject("PreviewSun");
                SceneManager.MoveGameObjectToScene(sunGo, previewScene);
                Light sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.intensity = 1.65f;
                sun.color = new Color(1f, 0.96f, 0.91f);
                sun.shadows = LightShadows.Soft;
                sunGo.transform.rotation = Quaternion.Euler(48f, -32f, 0f);
                created.Add(sunGo);

                var fillGo = new GameObject("PreviewFill");
                SceneManager.MoveGameObjectToScene(fillGo, previewScene);
                Light fill = fillGo.AddComponent<Light>();
                fill.type = LightType.Directional;
                fill.intensity = 0.55f;
                fill.color = new Color(0.74f, 0.84f, 0.98f);
                fill.shadows = LightShadows.None;
                fillGo.transform.rotation = Quaternion.Euler(35f, 145f, 0f);
                created.Add(fillGo);

                GameObject ground = CreatePreviewPrimitive(previewScene, created, PrimitiveType.Plane, "PreviewGround",
                    new Vector3(lookAt.x, 0f, lookAt.z), new Vector3(4.5f, 1f, 4.5f), new Color(0.24f, 0.27f, 0.29f));
                Object.DestroyImmediate(ground.GetComponent<Collider>());

                populate(previewScene, created);

                var camGo = new GameObject("PreviewCamera");
                SceneManager.MoveGameObjectToScene(camGo, previewScene);
                Camera cam = camGo.AddComponent<Camera>();
                cam.scene = previewScene;
                cam.orthographic = true;
                cam.orthographicSize = orthoSize;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 120f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.13f, 0.16f, 0.20f);
                cam.transform.position = camPos;
                cam.transform.LookAt(lookAt, Vector3.up);
                created.Add(camGo);

                rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
                tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
                cam.targetTexture = rt;
                cam.aspect = (float)width / height;
                for (int i = 0; i < 3; i++)
                {
                    cam.Render();
                }

                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;

                Color32[] px = tex.GetPixels32();
                int magenta = 0;
                for (int i = 0; i < px.Length; i++)
                {
                    if (px[i].r > 200 && px[i].b > 200 && px[i].g < 60) magenta++;
                }
                float magentaRatio = (float)magenta / px.Length;
                string fullPath = Path.Combine(outDir, fileName);
                File.WriteAllBytes(fullPath, tex.EncodeToPNG());
                return $"{fileName}: magenta={magentaRatio:P3}, path={fullPath}";
            }
            finally
            {
                ArtViewFactory.ClearAll();
                foreach (GameObject g in created)
                {
                    if (g != null) Object.DestroyImmediate(g);
                }
                if (rt != null)
                {
                    rt.Release();
                    Object.DestroyImmediate(rt);
                }
                if (tex != null)
                {
                    Object.DestroyImmediate(tex);
                }
                EditorSceneManager.ClosePreviewScene(previewScene);
            }
        }

        // ── 15. PlanetGroundSampler 只读契约（非 GenV6 恒 0f，仅家园星球表面生效，射线收敛 y=0）──

        private static void CheckPlanetGroundSamplerContract()
        {
            WorldPlanetView.Shutdown();
            ViewOrigin.Reset();
            bool activeObsOff = PlanetGroundSampler.IsActiveForObserved();
            bool activeHomeOff = PlanetGroundSampler.IsActiveForSite(HomeValleyLayout.RegionId);
            bool activeOtherOff = PlanetGroundSampler.IsActiveForSite("fractured_city");
            float sampleFlat = PlanetGroundSampler.SampleY(12.5f, -7.25f, true);
            float sampleNonPlanet = PlanetGroundSampler.SampleY(12.5f, -7.25f, false);
            bool rayOk = PlanetGroundSampler.TryRayToPlanetGround(
                new Ray(new Vector3(5f, 10f, -3f), Vector3.down),
                out Vector3 hitPt);
            bool rayExact = rayOk && Vector3.Distance(hitPt, new Vector3(5f, 0f, -3f)) < 1e-3f;

            Expect(!activeObsOff && !activeHomeOff && !activeOtherOff
                   && Mathf.Approximately(sampleFlat, 0f)
                   && Mathf.Approximately(sampleNonPlanet, 0f)
                   && rayExact,
                $"PlanetGroundSampler 非 GenV6 契约校验通过（obs={activeObsOff}, home={activeHomeOff}, other={activeOtherOff}, sample={sampleFlat:F3}, ray={hitPt}）");
        }

        // ── 16. 维修无人机 / 蜂群无人机真模装配与 DroneArtPresenter.Clear() 归零 ──

        private static void CheckDroneArtPresenterLifecycle()
        {
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "无人机真模测试缺少有效 art_content_map.json");
                return;
            }

            ArtViewFactory.SetAssetSource(source);
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            // 1) 直接装配 repair_drone 与 swarm_drone（TurretHead 布局保证零 -1m 垂直下沉）
            GameObject repairGo = new GameObject("TestRepairDrone");
            GameObject swarmGo = new GameObject("TestSwarmDrone");
            try
            {
                repairGo.transform.position = new Vector3(0f, DroneArtPresenter.RepairHoverHeightY, 0f);
                swarmGo.transform.position = new Vector3(3f, DroneArtPresenter.SwarmHoverHeightY, 0f);

                ArtInstanceHandle rh = ArtViewFactory.DressAsync(repairGo, "chassis", DroneArtPresenter.RepairDroneContentId, ArtAnchorLayout.TurretHead).GetAwaiter().GetResult();
                ArtInstanceHandle sh = ArtViewFactory.DressAsync(swarmGo, "chassis", DroneArtPresenter.SwarmDroneContentId, ArtAnchorLayout.TurretHead).GetAwaiter().GetResult();

                bool repairOk = rh != null && rh.HasActiveArt
                                && rh.transform.localPosition.sqrMagnitude < 1e-6f
                                && AllSubPartsUnitScale(rh.transform, out _);
                bool swarmOk = sh != null && sh.HasActiveArt
                               && sh.transform.localPosition.sqrMagnitude < 1e-6f
                               && AllSubPartsUnitScale(sh.transform, out _);
                Expect(repairOk && swarmOk,
                    $"维修无人机（{rh?.AssetId}）与蜂群无人机（{sh?.AssetId}）真模装配成功且零偏移/子部件全1缩放");
            }
            finally
            {
                ArtViewFactory.Undress(repairGo);
                ArtViewFactory.Undress(swarmGo);
                Object.DestroyImmediate(repairGo);
                Object.DestroyImmediate(swarmGo);
            }

            // 2) 通过真实 CombatSite + CombatFormModule 驱动 DroneArtPresenter.Sync -> Clear 归零
            var artMod = new PresentationArtModule();
            var cmbMod = new CombatFormModule();
            bool repairSynced = false;
            bool repairSkippedLowPoly = false;
            bool clearedZero = false;
            try
            {
                ArtViewFactory.SetAssetSource(source);
                ArtViewFactory.SetContentMap(map);

                PresentationSimHash.Run(
                    seed: 202611,
                    steps: 1,
                    featuresOn: true,
                    modules: new IPresentationModule[] { artMod, cmbMod },
                    inWorld: () =>
                    {
                        CombatSite site = CombatSites.Get(WorldView.ObservedSiteId);
                        if (site == null || site.IsDisposed || site.Kernel == null) return;
                        site.FrameRender(null, 0f);
                        if (site.Renderer != null) site.Renderer.Hologram = false;

                        int repairId = site.Kernel.Spawn(new CombatSpawn
                        {
                            ExtKey = -CombatSite.DroneKeyBase - 7,
                            Kind = CombatUnitKind.Structure,
                            Faction = CombatFaction.Player,
                            Behavior = CombatBehavior.HoldFire,
                            Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable,
                            Position = new double2(6.0, 6.0),
                            Home = new double2(6.0, 6.0),
                            Radius = 0.5f,
                            Health = 80f,
                            MaxHealth = 80f,
                            Weapon = CombatConst.None,
                            BehaviorProfile = CombatConst.None,
                        });

                        site.Kernel.Step(1f / 20f, site.Kernel.Time + 1.0 / 20.0);
                        var frame = new PresentationFrame(1f / 60f, 1f / 60f, site.Kernel.Time, 2L, 0f, false, true, WorldView.ObservedSiteId, null);
                        cmbMod.Tick(in frame);

                        repairSynced = DroneArtPresenter.RepairDroneCount == 1
                                       && DroneArtPresenter.DressedCount >= 1
                                       && DroneArtPresenter.IsDressedUnit(repairId);

                        repairSkippedLowPoly = true;
                        int instCount = cmbMod.Renderer != null ? cmbMod.Renderer.InstanceCount : 0;
                        for (int i = 0; i < instCount; i++)
                        {
                            if (cmbMod.Renderer.TryGetInstance(i, out FormInstance fi) && fi.UnitId == repairId)
                            {
                                repairSkippedLowPoly = false;
                                break;
                            }
                        }

                        DroneArtPresenter.Clear();
                        clearedZero = DroneArtPresenter.RepairDroneCount == 0
                                      && DroneArtPresenter.SwarmDroneCount == 0
                                      && DroneArtPresenter.DressedCount == 0
                                      && DroneArtPresenter.Root == null;
                    });
            }
            finally
            {
                DroneArtPresenter.Clear();
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
            }

            Expect(repairSynced && repairSkippedLowPoly && clearedZero && source.ActiveHandleCount == 0,
                $"DroneArtPresenter 托管维修无人机、防低模叠影与 Clear 归零通过（synced={repairSynced}, skippedLowPoly={repairSkippedLowPoly}, cleared={clearedZero}, handles={source.ActiveHandleCount}）");
        }

        // ── 17. 顶棚 3D RoofView（加载 bld_player_roof_base、正常/建造半透明/Ctrl+H 隐藏、零碰撞体、Clear 归零）──

        private static void CheckRoofViewFormalArtLifecycle()
        {
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "RoofView 测试缺少有效 art_content_map.json");
                return;
            }

            ArtViewFactory.SetAssetSource(source);
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            try
            {
                RoofView.Clear();
                CampaignState state = CampaignState.CreateNew("roof-test", "Standard", 1234);
                state.Weather ??= new WeatherState();
                state.Weather.Roofs = new RoofState
                {
                    Built = new[] { new RoofRecord { Bx = 0, By = 0 }, new RoofRecord { Bx = 1, By = 0 } },
                    Plans = Array.Empty<PlannedBeltRecord>(),
                    Hidden = false,
                };

                RoofView.Refresh(state, observed: true, buildMode: false);
                bool readyNormal = RoofView.FormalArtReady
                                   && RoofView.Visible
                                   && RoofView.Quads == 2
                                   && Mathf.Approximately(RoofView.Alpha, RoofView.NormalAlpha);

                GameObject roofGo = GameObject.Find("Roofs");
                bool zeroColliderAndFlatHidden = roofGo != null
                                                 && roofGo.GetComponentsInChildren<Collider>(true).Length == 0
                                                 && roofGo.GetComponent<MeshRenderer>() != null
                                                 && !roofGo.GetComponent<MeshRenderer>().enabled;

                RoofView.Refresh(state, observed: true, buildMode: true);
                bool buildModeAlphaOk = RoofView.Visible && Mathf.Approximately(RoofView.Alpha, RoofView.BuildAlpha);

                state.Weather.Roofs.Hidden = true;
                RoofView.Refresh(state, observed: true, buildMode: false);
                bool ctrlHHideOk = !RoofView.Visible;

                RoofView.Clear();
                bool clearedOk = !RoofView.FormalArtReady
                                 && RoofView.FormalDrawnCount == 0
                                 && source.ActiveHandleCount == 0;

                Expect(readyNormal && zeroColliderAndFlatHidden && buildModeAlphaOk && ctrlHHideOk && clearedOk,
                    $"RoofView 3D 顶棚全生命周期通过（ready={readyNormal}, zeroColFlatOff={zeroColliderAndFlatHidden}, buildAlpha={buildModeAlphaOk}, ctrlH={ctrlHHideOk}, cleared={clearedOk}, handles={source.ActiveHandleCount}）");
            }
            finally
            {
                RoofView.Clear();
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 18. 巨构 5 阶段 PresentationArt.ResolveBuildingContentId 与真实 Prefab 映射校验 ──

        private static void CheckMegastructure5StageContentIds()
        {
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "巨构 5 阶段测试缺少有效 art_content_map.json");
                return;
            }
            ArtViewFactory.SetAssetSource(source);
            ArtViewFactory.SetContentMap(map);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
            PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

            try
            {
                ConfigSystem.Instance.Load();
                MegastructureService.Reload();
                CampaignState state = CampaignState.CreateNew("mega-stage-test", "Standard", 2026);
                MegastructureState ms = MegastructureService.StateOf(state);
                var siteRec = new BuildingRecord
                {
                    BuildingId = "home_valley:mega_site",
                    BuildingTypeId = MegastructureService.TypeId,
                    ConstructionState = BuildingConstructionState.Operational,
                };

                string[] expectedStageIds =
                {
                    "mega_stage_anchor",
                    "mega_stage_energy",
                    "mega_stage_antenna",
                    "mega_stage_orbit",
                    "mega_stage_ignition",
                };

                var problems = new List<string>();
                if (MegastructureService.StageCount != 5)
                {
                    problems.Add($"StageCount={MegastructureService.StageCount}(应 5)");
                }
                else
                {
                    for (int i = 0; i < 5; i++)
                    {
                        ms.StageIndex = i;
                        string resolved = PresentationArt.ResolveBuildingContentId(siteRec, state);
                        if (resolved != expectedStageIds[i])
                        {
                            problems.Add($"stage[{i}]={resolved}(应 {expectedStageIds[i]})");
                        }
                        if (!map.TryResolveCatalogKey(resolved, out string loc, out _))
                        {
                            problems.Add($"{resolved} 未入 art_content_map");
                            continue;
                        }
                        GameObject pf = source.LoadPrefabAsync(loc).GetAwaiter().GetResult();
                        if (pf == null)
                        {
                            problems.Add($"{resolved}({loc}) Prefab 加载失败");
                        }
                        else
                        {
                            source.Release(pf);
                        }
                    }

                    // 完工态（StageIndex >= StageCount）必须返回 mega_stage_ignition
                    ms.StageIndex = MegastructureService.StageCount;
                    string doneId = PresentationArt.ResolveBuildingContentId(siteRec, state);
                    if (doneId != "mega_stage_ignition")
                    {
                        problems.Add($"AllDone={doneId}(应 mega_stage_ignition)");
                    }
                }

                Expect(problems.Count == 0 && source.ActiveHandleCount == 0,
                    $"巨构 5 阶段（anchor/energy/antenna/orbit/ignition）与完工态映射及 Prefab 加载全部通过（异常：{string.Join("；", problems)}，handles={source.ActiveHandleCount}）");
            }
            finally
            {
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 19. SiteGenVisuals / InteriorSiteController / RelayHallContent 全部 Prefab 资产键可加载 ──

        private static void CheckSiteGenAndInteriorPrefabKeys()
        {
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                Expect(false, "SiteGen/Interior 资产核查缺少有效 art_content_map.json");
                return;
            }

            var territories = new[] { "foundry", "silent", "pristine", "overclocked", "cinder", "white_tide", "whitetide", "nomad" };
            var keysToCheck = new HashSet<string>(StringComparer.Ordinal)
            {
                "env_prop_cliff",
                "env_prop_ruin",
                "env_pcg_pillar_base",
                "env_prop_data_terminal_base",
            };
            for (int i = 0; i < territories.Length; i++)
            {
                keysToCheck.Add(SiteGenVisuals.ResolveOutpostLocation(territories[i]));
            }
            if (map.TryResolveCatalogKey("poi_relay_terminal", out string poiLoc, out _))
            {
                keysToCheck.Add(poiLoc);
            }
            else
            {
                Expect(false, "poi_relay_terminal 未在 art_content_map.json 中绑定");
            }

            var problems = new List<string>();
            foreach (string loc in keysToCheck)
            {
                GameObject pf = source.LoadPrefabAsync(loc).GetAwaiter().GetResult();
                if (pf == null)
                {
                    problems.Add($"{loc}: Prefab 缺失");
                    continue;
                }
                if (!ArtMeshParts.TryGetParts(loc, pf, out ArtMeshParts parts, out string err) || parts.Count == 0)
                {
                    problems.Add($"{loc}: ArtMeshParts 抽取失败({err})");
                }
                source.Release(pf);
            }

            Expect(problems.Count == 0 && source.ActiveHandleCount == 0,
                $"SiteGenVisuals / InteriorSiteController / RelayHallContent 共 {keysToCheck.Count} 个正式 Prefab 全部可加载且句柄归零（异常：{string.Join("；", problems)}，handles={source.ActiveHandleCount}）");
        }

        // ── 20. VfxCueBinding 18 条第三方覆写预加载、无障碍降闪缩放、开关切换与 Unbind 归零 ──

        private static void CheckVfxThirdPartyOverridesAndFlashReduction()
        {
            var source = new EditorArtAssetSource();
            bool savedEnable = VfxCueBinding.EnableThirdPartyOverrides;
            bool savedPlayback = VfxCueBinding.VisualPlaybackEnabled;
            bool savedWasBound = VfxCueBinding.IsBound;
            try
            {
                ArtViewFactory.SetAssetSource(source);
                VfxCueBinding.Unbind();
                VfxCueBinding.VisualPlaybackEnabled = true;
                VfxCueBinding.EnableThirdPartyOverrides = true;
                VfxCueBinding.Bind();

                VfxCueBinding.PreloadAllPrefabsAsync().GetAwaiter().GetResult();
                int loadedOverrides = VfxCueBinding.LoadedThirdPartyOverrideCount;
                int loadedBase = VfxCueBinding.LoadedPrefabCount;
                Expect(VfxCueBinding.ExpectedPrefabCount == 63
                       && VfxCueBinding.AllPrefabNames.Length == 63
                       && VfxCueBinding.ThirdPartyOverrideCount == 18
                       && loadedOverrides == 18
                       && loadedBase == 63,
                    $"VfxCueBinding 63 基础槽 + 18 第三方覆写全部预加载成功（expected={VfxCueBinding.ExpectedPrefabCount}, overrides={loadedOverrides}/{VfxCueBinding.ThirdPartyOverrideCount}, base={loadedBase}/63）");

                // 实测第三方覆写实例生成与无障碍降闪缩放（0.45× Alpha）
                VfxPool.Clear();
                int hNormal = VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P2_Combat, Vector3.zero, 1f, 2f, ProceduralVfxRecipe.Burst, flashReducedOverride: false);
                int hReduced = VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P2_Combat, new Vector3(4f, 0f, 0f), 1f, 2f, ProceduralVfxRecipe.Burst, flashReducedOverride: true);
                int hMuzzle = VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, new Vector3(8f, 0f, 0f), 1f, 1f, ProceduralVfxRecipe.Spark, flashReducedOverride: false);

                bool activeTpOk = VfxCueBinding.ActiveThirdPartyVisualCount == 3 && hNormal > 0 && hReduced > 0 && hMuzzle > 0;
                bool alphaN = VfxCueBinding.TryInspectActiveVisualAlpha(hNormal, out _, out float maxNormalA);
                bool alphaR = VfxCueBinding.TryInspectActiveVisualAlpha(hReduced, out _, out float maxReducedA);
                bool flashScaleOk = alphaN && alphaR && maxNormalA > 0.1f && maxReducedA <= maxNormalA * 0.50f;
                Expect(activeTpOk && flashScaleOk,
                    $"第三方覆写激活播放与降闪 0.45× 实测通过（activeTp={VfxCueBinding.ActiveThirdPartyVisualCount}, normalA={maxNormalA:F3}, reducedA={maxReducedA:F3}）");

                // 关闭第三方覆写开关：自动清空池桶并回退基础 vfx_*
                VfxCueBinding.EnableThirdPartyOverrides = false;
                bool clearedOnToggleOff = VfxCueBinding.ActiveThirdPartyVisualCount == 0 && VfxCueBinding.ActiveVisualCount == 0;
                int hFallback = VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P2_Combat, Vector3.zero, 1f, 2f, ProceduralVfxRecipe.Burst, flashReducedOverride: false);
                bool fallbackUsedBase = hFallback > 0 && VfxCueBinding.ActiveVisualCount == 1 && VfxCueBinding.ActiveThirdPartyVisualCount == 0;
                VfxCueBinding.EnableThirdPartyOverrides = true;

                VfxCueBinding.Unbind();
                bool unboundZero = VfxCueBinding.LoadedThirdPartyOverrideCount == 0
                                   && VfxCueBinding.LoadedPrefabCount == 0
                                   && VfxCueBinding.ActiveThirdPartyVisualCount == 0
                                   && VfxCueBinding.ActiveVisualCount == 0
                                   && source.ActiveHandleCount == 0;
                Expect(clearedOnToggleOff && fallbackUsedBase && unboundZero,
                    $"EnableThirdPartyOverrides 切换回退基础槽与 Unbind 归零通过（toggleClear={clearedOnToggleOff}, fallbackBase={fallbackUsedBase}, unboundZero={unboundZero}, handles={source.ActiveHandleCount}）");
            }
            finally
            {
                VfxCueBinding.Unbind();
                VfxCueBinding.EnableThirdPartyOverrides = savedEnable;
                VfxCueBinding.VisualPlaybackEnabled = savedPlayback;
                if (savedWasBound) VfxCueBinding.Bind();
                ArtViewFactory.ResetOverrides();
            }
        }

        // ── 21. 第 2 轮主编辑器 DX11 离屏实拍 5 张视觉验收图（不进 Run()，无 [MenuItem]，不改当前场景）──

        public static string CaptureRound2AcceptanceShots(string outDir = null)
        {
            if (string.IsNullOrEmpty(outDir))
            {
                outDir = "C:/Users/wb143/.gemini/antigravity/brain/099e324b-39fd-4079-94c0-a64a12397de8";
            }
            Directory.CreateDirectory(outDir);

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                throw new InvalidOperationException("CaptureRound2AcceptanceShots requires a GPU graphics device.");
            }

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedArt = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);
            bool savedVfx = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VfxId);
            var source = new EditorArtAssetSource();
            ArtContentMap map = LoadRealMapOrNull();
            if (map == null || !map.IsValid)
            {
                throw new InvalidOperationException("art_content_map.json invalid or missing.");
            }

            var reportLines = new List<string>();
            try
            {
                ArtViewFactory.SetAssetSource(source);
                ArtViewFactory.SetContentMap(map);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, true);

                reportLines.Add(CaptureR2Shot1GrassTerrainGrounded(outDir));
                reportLines.Add(CaptureR2Shot2MegaStagesRoofTank(outDir));
                reportLines.Add(CaptureR2Shot3DronesSiteGenInterior(outDir));
                reportLines.Add(CaptureR2Shot4ThirdPartyVfxExplosions(outDir));
                reportLines.Add(CaptureR2Shot5VfxFlashReduction(outDir));
            }
            finally
            {
                VfxCueBinding.Unbind();
                RoofView.Clear();
                DroneArtPresenter.Clear();
                WorldPlanetView.Shutdown();
                HomeGridService.Invalidate();
                ViewOrigin.Reset();
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, savedArt);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VfxId, savedVfx);
            }

            string summary = string.Join("\n", reportLines) + $"\nRemainingHandles={source.ActiveHandleCount}";
            Debug.Log("[ArtResolveValidate.CaptureRound2AcceptanceShots]\n" + summary);
            return summary;
        }

        private static string CaptureR2Shot1GrassTerrainGrounded(string outDir)
        {
            const int width = 1280;
            const int height = 720;
            Scene previewScene = EditorSceneManager.NewPreviewScene();
            var created = new List<GameObject>();
            RenderTexture rt = null;
            Texture2D tex = null;
            try
            {
                ConfigSystem.Instance.Load();
                GridContent.Reload();
                WorldGenContent.Reload();
                ViewOrigin.Reset();

                CampaignState genV6Campaign = MainMenuUI.BuildNewCampaignState(
                    "r2-grass-capture",
                    20261217,
                    WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId),
                    DifficultyService.Preset(DifficultyService.Standard));
                genV6Campaign.Grid.TerrainSourceId = TerrainV6GridSource.Id;

                GridCell pivot = HomeGridService.CorePivot(genV6Campaign);
                WorldPlanetView.SetVisible(true);
                WorldPlanetView.Tick(genV6Campaign, pivot);

                GameObject planetRoot = GameObject.Find("[PlanetView]");
                if (planetRoot != null)
                {
                    SceneManager.MoveGameObjectToScene(planetRoot, previewScene);
                }

                // 在核心周边寻找一处带起伏草地坡面、无深水的实拍点（优先绿草/丛林带轻微坡度）
                float cx = pivot.X;
                float cz = pivot.Y;
                float bestScore = -999f;
                float bestVar = 0f;
                TerrainV6GridSource v6Src = HomeGridService.BoundMap(genV6Campaign)?.TerrainSource as TerrainV6GridSource;
                for (int oz = -72; oz <= 72; oz += 8)
                {
                    for (int ox = -72; ox <= 72; ox += 8)
                    {
                        float tx = pivot.X + ox;
                        float tz = pivot.Y + oz;
                        float h0 = PlanetGroundSampler.SampleY(tx, tz, true);
                        float h1 = PlanetGroundSampler.SampleY(tx + 6f, tz, true);
                        float h2 = PlanetGroundSampler.SampleY(tx - 6f, tz, true);
                        float h3 = PlanetGroundSampler.SampleY(tx, tz + 6f, true);
                        float h4 = PlanetGroundSampler.SampleY(tx, tz - 6f, true);
                        float minH = Mathf.Min(h0, Mathf.Min(Mathf.Min(h1, h2), Mathf.Min(h3, h4)));
                        float maxH = Mathf.Max(h0, Mathf.Max(Mathf.Max(h1, h2), Mathf.Max(h3, h4)));
                        float span = maxH - minH;
                        if (minH > -0.15f && maxH < 2.4f && span < 1.8f)
                        {
                            float score = span;
                            if (v6Src != null)
                            {
                                v6Src.Sample(Mathf.RoundToInt(tx), Mathf.RoundToInt(tz), out byte tCode, out _);
                                string tId = GridContent.TerrainByCode(tCode)?.Id ?? string.Empty;
                                if (tId.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0
                                    || tId.IndexOf("jungle", StringComparison.OrdinalIgnoreCase) >= 0
                                    || tId.IndexOf("meadow", StringComparison.OrdinalIgnoreCase) >= 0
                                    || tId.IndexOf("forest", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    score += 10f;
                                }
                            }
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestVar = span;
                                cx = tx;
                                cz = tz;
                            }
                        }
                    }
                }
                // 确保选定实拍点周边 chunk 已生成并保留在 previewScene
                WorldPlanetView.Tick(genV6Campaign, new GridCell(Mathf.RoundToInt(cx), Mathf.RoundToInt(cz)));
                if (planetRoot != null && planetRoot.scene != previewScene)
                {
                    planetRoot.transform.SetParent(null, true);
                    SceneManager.MoveGameObjectToScene(planetRoot, previewScene);
                }

                float centerY = PlanetGroundSampler.SampleY(cx, cz, true);

                var sunGo = new GameObject("R2Sun");
                SceneManager.MoveGameObjectToScene(sunGo, previewScene);
                Light sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.intensity = 1.75f;
                sun.color = new Color(1f, 0.96f, 0.90f);
                sun.shadows = LightShadows.Soft;
                sunGo.transform.rotation = Quaternion.Euler(46f, -35f, 0f);
                created.Add(sunGo);

                // 放置建筑（使用真实 PlanetGroundSampler.SampleY）
                var buildings = new (string Id, float dx, float dz, float w, float d)[]
                {
                    ("generator", -4.5f, 2.5f, 3f, 3f),
                    ("warehouse", 2.5f, 3.0f, 5f, 3f),
                };
                foreach (var b in buildings)
                {
                    float wx = cx + b.dx, wz = cz + b.dz;
                    float gy = PlanetGroundSampler.SampleY(wx, wz, true);
                    GameObject go = CreatePreviewPrimitive(previewScene, created, PrimitiveType.Cube, $"Bld_{b.Id}",
                        new Vector3(wx, gy + 1.0f, wz), new Vector3(b.w, 2f, b.d), Color.gray);
                    ArtViewFactory.DressAsync(go, "building", b.Id, ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                }

                // 放置轻/重防御炮塔（地面底座 + 武器头均按 PlanetGroundSampler 贴地）
                {
                    float tx = cx - 4.5f, tz = cz - 2.8f;
                    float tgy = PlanetGroundSampler.SampleY(tx, tz, true);
                    GameObject tb = CreatePreviewPrimitive(previewScene, created, PrimitiveType.Cube, "TurretBase_G",
                        new Vector3(tx, tgy + 1f, tz), new Vector3(2f, 2f, 2f), Color.gray);
                    ArtViewFactory.DressAsync(tb, "building", "turret_light", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();
                    var th = new GameObject("TurretHead_G");
                    SceneManager.MoveGameObjectToScene(th, previewScene);
                    th.transform.position = new Vector3(tx, tgy + 1.7f, tz);
                    th.transform.rotation = Quaternion.Euler(0f, 35f, 0f);
                    created.Add(th);
                    PresentationArt.DressTurret(th, "t_grass", "comp_gun", false);
                }

                // 放置玩家机甲（轮式 + 履带）贴合起伏草地
                var mechs = new (string Chassis, string Weapon, float dx, float dz)[]
                {
                    ("chassis_wheel", "comp_gun", -0.5f, -3.2f),
                    ("chassis_track", "comp_cannon", 3.2f, -3.0f),
                };
                foreach (var m in mechs)
                {
                    float wx = cx + m.dx, wz = cz + m.dz;
                    float gy = PlanetGroundSampler.SampleY(wx, wz, true);
                    GameObject go = CreatePreviewPrimitive(previewScene, created, PrimitiveType.Capsule, $"Mech_{m.Chassis}",
                        new Vector3(wx, gy + 1.0f, wz), Vector3.one, Color.gray);
                    ArtViewFactory.DressAsync(go, "machine", m.Chassis, ArtAnchorLayout.UnitCapsule, weaponContentId: m.Weapon).GetAwaiter().GetResult();
                }

                // 放置一段传送带与管线（每格采样 PlanetGroundSampler.SampleY）
                for (int i = 0; i < 6; i++)
                {
                    float bx = cx - 2.5f + i;
                    float bz = cz - 0.5f;
                    float bgy = PlanetGroundSampler.SampleY(bx, bz, true);
                    GameObject beltGo = CreatePreviewPrimitive(previewScene, created, PrimitiveType.Cube, $"Belt_{i}",
                        new Vector3(bx, bgy + 0.5f, bz), Vector3.one, Color.gray);
                    ArtViewFactory.DressAsync(beltGo, "logistics", i < 3 ? "belt_t1" : "belt_t2", ArtAnchorLayout.BuildingCube, visualYawDeg: 90f).GetAwaiter().GetResult();

                    float pz = cz + 0.8f;
                    float pgy = PlanetGroundSampler.SampleY(bx, pz, true);
                    GameObject pipeGo = CreatePreviewPrimitive(previewScene, created, PrimitiveType.Cube, $"Pipe_{i}",
                        new Vector3(bx, pgy + 0.5f, pz), Vector3.one, Color.gray);
                    ArtViewFactory.DressAsync(pipeGo, "logistics", i == 2 ? "pump" : (i == 4 ? "valve" : "pipe"), ArtAnchorLayout.BuildingCube, visualYawDeg: 90f).GetAwaiter().GetResult();
                }

                var camGo = new GameObject("R2Cam1");
                SceneManager.MoveGameObjectToScene(camGo, previewScene);
                Camera cam = camGo.AddComponent<Camera>();
                cam.scene = previewScene;
                cam.orthographic = false;
                cam.fieldOfView = 36f;
                cam.nearClipPlane = 0.2f;
                cam.farClipPlane = 200f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.45f, 0.62f, 0.78f);
                cam.transform.position = new Vector3(cx + 1.5f, centerY + 12.5f, cz - 15.5f);
                cam.transform.LookAt(new Vector3(cx, centerY + 0.8f, cz), Vector3.up);
                created.Add(camGo);

                rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
                tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
                cam.targetTexture = rt;
                cam.aspect = (float)width / height;
                for (int i = 0; i < 3; i++) cam.Render();

                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;

                float magentaRatio = ComputeMagentaRatio(tex);
                string fullPath = Path.Combine(outDir, "verify_r2_01_grass_terrain_grounded.png");
                File.WriteAllBytes(fullPath, tex.EncodeToPNG());
                return $"verify_r2_01_grass_terrain_grounded.png: magenta={magentaRatio:P3}, genV6={WorldPlanetView.GenV6Active}, centerY={centerY:F2}m, span={bestVar:F2}m, path={fullPath}";
            }
            finally
            {
                ArtViewFactory.ClearAll();
                WorldPlanetView.Shutdown();
                HomeGridService.Invalidate();
                foreach (GameObject g in created) if (g != null) Object.DestroyImmediate(g);
                if (rt != null) { rt.Release(); Object.DestroyImmediate(rt); }
                if (tex != null) Object.DestroyImmediate(tex);
                EditorSceneManager.ClosePreviewScene(previewScene);
            }
        }

        private static string CaptureR2Shot2MegaStagesRoofTank(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_r2_02_mega_stages_and_roof_tank.png", new Vector3(0f, 18f, -21f), new Vector3(0f, 1.8f, 0f), 11.5f, (scene, created) =>
            {
                // 后排：巨构 3 个代表阶段（地基 / 能源 / 点火）按等比缩略展示对比
                var stages = new (string Id, Vector3 Pos)[]
                {
                    ("mega_stage_anchor", new Vector3(-9.5f, 0f, 5.0f)),
                    ("mega_stage_energy", new Vector3(0f, 0f, 5.0f)),
                    ("mega_stage_ignition", new Vector3(9.5f, 0f, 5.0f)),
                };
                foreach (var st in stages)
                {
                    GameObject go = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, $"Mega_{st.Id}",
                        new Vector3(st.Pos.x, 1.0f, st.Pos.z), new Vector3(6f, 2f, 6f), Color.gray);
                    ArtViewFactory.DressAsync(go, "building", st.Id, ArtAnchorLayout.BuildingCube, visualScale: 0.45f).GetAwaiter().GetResult();
                }

                // 前排左/中：3D 顶棚真模（正常不透明 PBR vs 建造模式半透明）
                GameObject roofNormal = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Roof_Normal",
                    new Vector3(-7.0f, 1.0f, -4.5f), new Vector3(4f, 2f, 4f), Color.gray);
                ArtViewFactory.DressAsync(roofNormal, "building", "roof", ArtAnchorLayout.BuildingCube, visualScale: 4f / 3f).GetAwaiter().GetResult();

                GameObject roofBuild = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "Roof_BuildAlpha",
                    new Vector3(-0.5f, 1.0f, -4.5f), new Vector3(4f, 2f, 4f), Color.gray);
                ArtInstanceHandle roofBuildH = ArtViewFactory.DressAsync(roofBuild, "building", "roof", ArtAnchorLayout.BuildingCube, visualScale: 4f / 3f).GetAwaiter().GetResult();
                if (roofBuildH != null)
                {
                    Shader soft = PresentationMaterials.FindSoftParticleShader();
                    var transMat = new Material(soft) { hideFlags = HideFlags.DontSave, renderQueue = (int)RenderQueue.Transparent + 1 };
                    if (transMat.HasProperty("_BaseMap")) transMat.SetTexture("_BaseMap", Texture2D.whiteTexture);
                    Color c = new Color(0.76f, 0.86f, 0.94f, RoofView.BuildAlpha);
                    if (transMat.HasProperty("_BaseColor")) transMat.SetColor("_BaseColor", c);
                    if (transMat.HasProperty("_Color")) transMat.SetColor("_Color", c);
                    if (transMat.HasProperty("_SrcBlend")) transMat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                    if (transMat.HasProperty("_DstBlend")) transMat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                    foreach (MeshRenderer mr in roofBuildH.GetComponentsInChildren<MeshRenderer>(true))
                    {
                        var arr = new Material[Mathf.Max(1, mr.sharedMaterials.Length)];
                        for (int k = 0; k < arr.Length; k++) arr[k] = transMat;
                        mr.sharedMaterials = arr;
                        mr.shadowCastingMode = ShadowCastingMode.Off;
                    }
                    // 顶棚下方放一台轮式机甲，展示建造模式半透明顶棚下清晰可见内部物体
                    GameObject underMech = CreatePreviewPrimitive(scene, created, PrimitiveType.Capsule, "UnderRoofMech",
                        new Vector3(-0.5f, 1.0f, -4.5f), Vector3.one, Color.gray);
                    ArtViewFactory.DressAsync(underMech, "machine", "chassis_wheel", ArtAnchorLayout.UnitCapsule, weaponContentId: "comp_gun").GetAwaiter().GetResult();
                }

                // 前排右：管线储罐 3D 真模（tank，0.48× 单格校准）与前后管线串联
                for (int i = 0; i < 5; i++)
                {
                    string cid = i == 2 ? "tank" : (i == 1 ? "pump" : "pipe");
                    float vScale = i == 2 ? 0.48f : 1f;
                    GameObject pGo = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, $"PipeTank_{i}",
                        new Vector3(5.0f + i * 1.15f, 0.5f, -4.5f), Vector3.one, Color.gray);
                    ArtViewFactory.DressAsync(pGo, "logistics", cid, ArtAnchorLayout.BuildingCube, visualScale: vScale, visualYawDeg: 90f).GetAwaiter().GetResult();
                }
            });
        }

        private static string CaptureR2Shot3DronesSiteGenInterior(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_r2_03_drones_and_sitegen_interior.png", new Vector3(0f, 10.5f, -13.5f), new Vector3(0f, 1.2f, 0f), 7.2f, (scene, created) =>
            {
                // 左区：维修无人机（1.45m）+ 升级 0.16->0.08 渐变修理光束 + 被修建筑 + 蜂群无人机（1.35m）
                GameObject repairTarget = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "RepairTarget",
                    new Vector3(-6.2f, 1.0f, -2.0f), new Vector3(2f, 2f, 2f), Color.gray);
                ArtViewFactory.DressAsync(repairTarget, "building", "shield_gen", ArtAnchorLayout.BuildingCube).GetAwaiter().GetResult();

                var repairDrone = new GameObject("RepairDrone_Show");
                SceneManager.MoveGameObjectToScene(repairDrone, scene);
                repairDrone.transform.position = new Vector3(-4.0f, DroneArtPresenter.RepairHoverHeightY, -2.0f);
                repairDrone.transform.rotation = Quaternion.Euler(0f, -90f, 0f);
                created.Add(repairDrone);
                ArtViewFactory.DressAsync(repairDrone, "chassis", DroneArtPresenter.RepairDroneContentId, ArtAnchorLayout.TurretHead).GetAwaiter().GetResult();

                var beamGo = new GameObject("RepairBeam_Show");
                SceneManager.MoveGameObjectToScene(beamGo, scene);
                LineRenderer lr = beamGo.AddComponent<LineRenderer>();
                lr.useWorldSpace = true;
                lr.positionCount = 2;
                lr.widthMultiplier = 1f;
                lr.startWidth = 0.16f;
                lr.endWidth = 0.08f;
                lr.sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Glow, new Color(0.35f, 1f, 0.55f, 0.92f));
                lr.SetPosition(0, new Vector3(-4.0f, DroneArtPresenter.RepairHoverHeightY, -2.0f));
                lr.SetPosition(1, new Vector3(-6.2f, 0.6f, -2.0f));
                created.Add(beamGo);

                var swarmDrone = new GameObject("SwarmDrone_Show");
                SceneManager.MoveGameObjectToScene(swarmDrone, scene);
                swarmDrone.transform.position = new Vector3(-5.0f, DroneArtPresenter.SwarmHoverHeightY, 2.2f);
                swarmDrone.transform.rotation = Quaternion.Euler(0f, 30f, 0f);
                created.Add(swarmDrone);
                ArtViewFactory.DressAsync(swarmDrone, "chassis", DroneArtPresenter.SwarmDroneContentId, ArtAnchorLayout.TurretHead).GetAwaiter().GetResult();

                // 中区：野外据点（env_prop_outpost_foundry）+ 悬崖（env_prop_cliff）+ 废墟（env_prop_ruin）
                var outpost = new GameObject("Outpost_Foundry");
                SceneManager.MoveGameObjectToScene(outpost, scene);
                outpost.transform.position = new Vector3(0.5f, 0f, 1.5f);
                created.Add(outpost);
                ArtViewFactory.DressAsync(outpost, "env", "env_prop_outpost_foundry", ArtAnchorLayout.TurretHead, directBaseLocation: "env_prop_outpost_foundry").GetAwaiter().GetResult();

                var cliff = new GameObject("Cliff_Show");
                SceneManager.MoveGameObjectToScene(cliff, scene);
                cliff.transform.position = new Vector3(-1.4f, 0f, -2.4f);
                created.Add(cliff);
                ArtViewFactory.DressAsync(cliff, "env", "env_prop_cliff", ArtAnchorLayout.TurretHead, directBaseLocation: "env_prop_cliff", visualScale: 1.4f).GetAwaiter().GetResult();

                var ruin = new GameObject("Ruin_Show");
                SceneManager.MoveGameObjectToScene(ruin, scene);
                ruin.transform.position = new Vector3(1.8f, 0f, -2.4f);
                created.Add(ruin);
                ArtViewFactory.DressAsync(ruin, "env", "env_prop_ruin", ArtAnchorLayout.TurretHead, directBaseLocation: "env_prop_ruin", visualScale: 1.1f).GetAwaiter().GetResult();

                // 右区：室内立柱/门框（env_pcg_pillar_base）+ 室内终端（poi_relay_terminal）
                GameObject pillar = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "InteriorPillar",
                    new Vector3(5.6f, 1.5f, 2.2f), new Vector3(2f, 3f, 2f), Color.gray);
                ArtViewFactory.DressAsync(pillar, "env", "env_pcg_pillar_base", ArtAnchorLayout.BuildingCube, directBaseLocation: "env_pcg_pillar_base", visualScale: 0.95f).GetAwaiter().GetResult();

                GameObject frameL = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "ExitFrameL",
                    new Vector3(4.5f, 1.5f, -2.2f), new Vector3(0.6f, 3f, 0.6f), Color.gray);
                ArtViewFactory.DressAsync(frameL, "env", "env_pcg_pillar_base", ArtAnchorLayout.BuildingCube, directBaseLocation: "env_pcg_pillar_base", visualScale: 0.55f).GetAwaiter().GetResult();
                GameObject frameR = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "ExitFrameR",
                    new Vector3(6.9f, 1.5f, -2.2f), new Vector3(0.6f, 3f, 0.6f), Color.gray);
                ArtViewFactory.DressAsync(frameR, "env", "env_pcg_pillar_base", ArtAnchorLayout.BuildingCube, directBaseLocation: "env_pcg_pillar_base", visualScale: 0.55f).GetAwaiter().GetResult();

                var terminal = new GameObject("PoiTerminal_Show");
                SceneManager.MoveGameObjectToScene(terminal, scene);
                terminal.transform.position = new Vector3(5.7f, 0f, -0.2f);
                created.Add(terminal);
                ArtViewFactory.DressAsync(terminal, "env", "poi_relay_terminal", ArtAnchorLayout.TurretHead, visualScale: 1.5f).GetAwaiter().GetResult();
            });
        }

        private static string CaptureR2Shot4ThirdPartyVfxExplosions(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_r2_04_thirdparty_vfx_explosions.png", new Vector3(0f, 11f, -15f), new Vector3(0f, 1.4f, 0f), 7.8f, (scene, created) =>
            {
                VfxCueBinding.Unbind();
                VfxCueBinding.VisualPlaybackEnabled = true;
                VfxCueBinding.EnableThirdPartyOverrides = true;
                VfxCueBinding.Bind();
                VfxCueBinding.PreloadAllPrefabsAsync().GetAwaiter().GetResult();

                // 暗色地板提升爆炸与火光视觉对比度
                GameObject darkStage = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "VfxDarkFloor",
                    new Vector3(0f, -0.02f, 0f), new Vector3(40f, 0.04f, 40f), new Color(0.14f, 0.17f, 0.21f));
                Object.DestroyImmediate(darkStage.GetComponent<Collider>());

                // 地面参考比例机甲（1m = 1格），对照特效真实尺寸比例
                GameObject refMech = CreatePreviewPrimitive(scene, created, PrimitiveType.Capsule, "ScaleRefMech",
                    new Vector3(0f, 1f, -4.5f), Vector3.one, Color.gray);
                ArtViewFactory.DressAsync(refMech, "machine", "chassis_track", ArtAnchorLayout.UnitCapsule, weaponContentId: "comp_cannon").GetAwaiter().GetResult();

                // 后排：DAVFX 6D 光照爆炸（Explosion 1 / Explosion 3 / Explosion 15）
                VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P2_Combat, new Vector3(-6.2f, 0.2f, 2.2f), 1.4f, 3f, ProceduralVfxRecipe.Burst, false);
                VfxCueBinding.SpawnByPrefab("vfx_reaction_deflagrate", VfxPriority.P1_ReactionFaction, new Vector3(0f, 0.2f, 2.2f), 1.4f, 3f, ProceduralVfxRecipe.Burst, false);
                VfxCueBinding.SpawnByPrefab("vfx_reaction_molten_overload", VfxPriority.P1_ReactionFaction, new Vector3(6.2f, 0.2f, 2.2f), 1.4f, 3f, ProceduralVfxRecipe.Burst, false);

                // 前排：Piloto Studio（Light Muzzle / Light hit / Air Strike / Smoke Granade / Mark Debuff）
                VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, new Vector3(-7.0f, 0.9f, -1.8f), 1.4f, 2f, ProceduralVfxRecipe.Spark, false);
                VfxCueBinding.SpawnByPrefab("vfx_attack_hit", VfxPriority.P2_Combat, new Vector3(-3.5f, 0.9f, -1.8f), 1.4f, 2f, ProceduralVfxRecipe.Spark, false);
                VfxCueBinding.SpawnByPrefab("vfx_carrier_area", VfxPriority.P1_ReactionFaction, new Vector3(0.5f, 0.2f, -1.8f), 1.4f, 3f, ProceduralVfxRecipe.Burst, false);
                VfxCueBinding.SpawnByPrefab("vfx_attack_overheat", VfxPriority.P2_Combat, new Vector3(4.5f, 0.2f, -1.8f), 1.4f, 3f, ProceduralVfxRecipe.SteamPuff, false);
                VfxCueBinding.SpawnByPrefab("vfx_reaction_marked_hop", VfxPriority.P1_ReactionFaction, new Vector3(7.6f, 0.3f, -1.8f), 1.4f, 3f, ProceduralVfxRecipe.Ring, false);

                GameObject vfxRoot = GameObject.Find("[VfxPool]");
                if (vfxRoot != null)
                {
                    vfxRoot.transform.SetParent(null, true);
                    SceneManager.MoveGameObjectToScene(vfxRoot, scene);
                    foreach (Transform t in vfxRoot.GetComponentsInChildren<Transform>(true))
                    {
                        t.gameObject.hideFlags = HideFlags.None;
                    }
                    foreach (Transform child in vfxRoot.transform)
                    {
                        if (!child.gameObject.activeSelf) continue;
                        float peakT = child.name.Contains("muzzle") || child.name.Contains("_hit")
                            ? 0.08f
                            : (child.name.Contains("overheat") || child.name.Contains("marked") || child.name.Contains("carrier") ? 0.32f : 0.22f);
                        foreach (ParticleSystem ps in child.GetComponentsInChildren<ParticleSystem>(true))
                        {
                            ps.Simulate(peakT, false, true, true);
                        }
                    }
                }
            });
        }

        private static string CaptureR2Shot5VfxFlashReduction(string outDir)
        {
            return RenderPreviewShot(outDir, "verify_r2_05_vfx_flash_reduction.png", new Vector3(0f, 9.5f, -13.5f), new Vector3(0f, 1.3f, 0f), 6.5f, (scene, created) =>
            {
                VfxCueBinding.Unbind();
                VfxCueBinding.VisualPlaybackEnabled = true;
                VfxCueBinding.EnableThirdPartyOverrides = true;
                VfxCueBinding.Bind();
                VfxCueBinding.PreloadAllPrefabsAsync().GetAwaiter().GetResult();

                // 暗色地板提升正常态 vs 降闪态的视觉对比度
                GameObject darkStage = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "VfxDarkFloor5",
                    new Vector3(0f, -0.02f, 0f), new Vector3(40f, 0.04f, 40f), new Color(0.14f, 0.17f, 0.21f));
                Object.DestroyImmediate(darkStage.GetComponent<Collider>());

                // 中线分隔条：左 = 降闪关（正常 100% 亮度），右 = 降闪开（0.45× Alpha / 0.70× 幅度）
                GameObject divider = CreatePreviewPrimitive(scene, created, PrimitiveType.Cube, "FlashDivider",
                    new Vector3(0f, 0.05f, 0f), new Vector3(0.12f, 0.08f, 10f), new Color(0.75f, 0.85f, 0.95f));
                Object.DestroyImmediate(divider.GetComponent<Collider>());

                // 左侧（flashReduced = false）
                VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P2_Combat, new Vector3(-4.2f, 0.2f, 1.6f), 1.5f, 3f, ProceduralVfxRecipe.Burst, flashReducedOverride: false);
                VfxCueBinding.SpawnByPrefab("vfx_reaction_fuel_blast", VfxPriority.P1_ReactionFaction, new Vector3(-4.2f, 0.2f, -2.0f), 1.5f, 3f, ProceduralVfxRecipe.Burst, flashReducedOverride: false);
                VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, new Vector3(-1.8f, 0.8f, -0.2f), 1.6f, 2f, ProceduralVfxRecipe.Spark, flashReducedOverride: false);

                // 右侧（flashReduced = true）
                VfxCueBinding.SpawnByPrefab("vfx_attack_explosion", VfxPriority.P2_Combat, new Vector3(4.2f, 0.2f, 1.6f), 1.5f, 3f, ProceduralVfxRecipe.Burst, flashReducedOverride: true);
                VfxCueBinding.SpawnByPrefab("vfx_reaction_fuel_blast", VfxPriority.P1_ReactionFaction, new Vector3(4.2f, 0.2f, -2.0f), 1.5f, 3f, ProceduralVfxRecipe.Burst, flashReducedOverride: true);
                VfxCueBinding.SpawnByPrefab("vfx_attack_muzzle", VfxPriority.P2_Combat, new Vector3(1.8f, 0.8f, -0.2f), 1.6f, 2f, ProceduralVfxRecipe.Spark, flashReducedOverride: true);

                GameObject vfxRoot = GameObject.Find("[VfxPool]");
                if (vfxRoot != null)
                {
                    vfxRoot.transform.SetParent(null, true);
                    SceneManager.MoveGameObjectToScene(vfxRoot, scene);
                    foreach (Transform t in vfxRoot.GetComponentsInChildren<Transform>(true))
                    {
                        t.gameObject.hideFlags = HideFlags.None;
                    }
                    foreach (Transform child in vfxRoot.transform)
                    {
                        if (!child.gameObject.activeSelf) continue;
                        float peakT = child.name.Contains("muzzle") ? 0.08f : 0.20f;
                        foreach (ParticleSystem ps in child.GetComponentsInChildren<ParticleSystem>(true))
                        {
                            ps.Simulate(peakT, false, true, true);
                        }
                    }
                }
            });
        }

        private static float ComputeMagentaRatio(Texture2D tex)
        {
            Color32[] px = tex.GetPixels32();
            int magenta = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i].r > 200 && px[i].b > 200 && px[i].g < 60) magenta++;
            }
            return (float)magenta / px.Length;
        }

        private static GameObject CreatePreviewPrimitive(Scene scene, List<GameObject> created, PrimitiveType type, string name, Vector3 pos, Vector3 scale, Color color)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            SceneManager.MoveGameObjectToScene(go, scene);
            go.transform.position = pos;
            go.transform.localScale = scale;
            MeshRenderer mr = go.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, color);
            }
            created.Add(go);
            return go;
        }

        private static bool TryComputeWorldMeshBounds(Transform root, out Bounds bounds)
        {
            bounds = default;
            if (root == null) return false;
            MeshFilter[] filters = root.GetComponentsInChildren<MeshFilter>(true);
            bool initialized = false;
            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter mf = filters[i];
                if (mf == null || mf.sharedMesh == null || !mf.gameObject.activeInHierarchy) continue;
                MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                if (mr != null && !mr.enabled) continue;

                Bounds lb = mf.sharedMesh.bounds;
                Vector3 c = lb.center;
                Vector3 e = lb.extents;
                Matrix4x4 m = mf.transform.localToWorldMatrix;
                for (int sx = -1; sx <= 1; sx += 2)
                {
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 wp = m.MultiplyPoint3x4(new Vector3(c.x + sx * e.x, c.y + sy * e.y, c.z + sz * e.z));
                            if (!initialized)
                            {
                                bounds = new Bounds(wp, Vector3.zero);
                                initialized = true;
                            }
                            else
                            {
                                bounds.Encapsulate(wp);
                            }
                        }
                    }
                }
            }
            return initialized;
        }

        private static bool AllSubPartsUnitScale(Transform anchor, out string badScale)
        {
            badScale = null;
            if (anchor == null) return false;
            foreach (Transform t in anchor.GetComponentsInChildren<Transform>(true))
            {
                if (t == anchor) continue;
                if (Vector3.Distance(t.localScale, Vector3.one) > 1e-4f)
                {
                    badScale = $"{t.name}={t.localScale}";
                    return false;
                }
            }
            return true;
        }

        private static ArtContentMap LoadRealMapOrNull()
        {
            string mapPath = "Assets/GameRes/Raw/Configs/ArtBinding/art_content_map.json";
            if (!File.Exists(mapPath)) return ArtContentMap.Missing($"文件不存在: {mapPath}");
            return ArtContentMap.LoadFromJson(File.ReadAllText(mapPath), out _, out _);
        }

        private static GameObject CreateCubeHitbox(string name, Vector3 scale)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.localScale = scale;
            return go;
        }

        private static GameObject CreateCapsuleHitbox(string name)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = name;
            go.transform.position = new Vector3(0f, 1f, 0f);
            return go;
        }
    }
}
