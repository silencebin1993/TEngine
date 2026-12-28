// PL-ART-01 / M2 自动化自检段（注册进 PresentationValidate.Segments），无 [MenuItem]。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.UI.Common;
using GameLogic.View.Presentation.Art;
using UnityEditor;
using UnityEngine;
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
            }
            finally
            {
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
