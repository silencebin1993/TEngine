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
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.UI.Common;
using GameLogic.View.Presentation.Art;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Combat;
using GameLogic.View.Presentation.Indicators;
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
            }
            finally
            {
                BuildingArtStateHelper.Reset();
                BuildGhostArtPreview.ReleaseSharedMaterials();
                RaidEnemyArtPresenter.Clear();
                ArtViewFactory.ClearAll();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
                ArtViewFactory.ResetOverrides();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, savedArt);
            }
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
                    string body = hvText.Substring(idx, Math.Min(1600, hvText.Length - idx));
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

                overlay.SyncNow(beltKernel, pipeKernel, 1f, 1f);

                var emptyKinds = new List<string>();
                for (int k = 0; k < LogisticsArtOverlay.KindCount; k++)
                {
                    if (overlay.GetBucketCount(k) <= 0)
                    {
                        emptyKinds.Add(LogisticsArtOverlay.GetContentId(k));
                    }
                }
                Expect(emptyKinds.Count == 0 && overlay.ActiveBeltInstanceCount >= 8 && overlay.ActivePipeInstanceCount >= 3,
                    $"全部 11 种物流渲染桶均有实例（beltInst={overlay.ActiveBeltInstanceCount}, pipeInst={overlay.ActivePipeInstanceCount}, 空桶：{string.Join(",", emptyKinds)}）");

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
