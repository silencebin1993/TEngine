using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using BinGames.PresentationLab.ArtPreview;
using UnityEditor;
using UnityEngine;

namespace BinGames.EditorTools.QA
{
    /// <summary>
    /// 美术预览台目录扫描、9 分类映射、关键字搜索与独立审查记录持久化自检（纯命令行 -executeMethod 入口，不注册菜单项）。
    /// </summary>
    public static class ArtPreviewCatalogSelfCheck
    {
        private const int ExpectedActorCount = 189;
        private const int ExpectedEnvironmentCount = 87;
        private const int ExpectedBasePackageCount = ExpectedActorCount + ExpectedEnvironmentCount;
        private const int ExpectedFilterTabCount = 9;
        private const string TempReviewFilePath = "G:/AI-Work/Temp/art_integration/review_store_selfcheck.json";

        private static int _pass;
        private static int _fail;

        /// <summary>
        /// 命令行入口：全部通过打印 <c>[ART_PREVIEW_CATALOG_SELFCHECK_OK]</c> 并退出 0，否则退出 1。
        /// </summary>
        public static void RunFromCommandLine()
        {
            _pass = 0;
            _fail = 0;

            try
            {
                CheckCatalogCountsAndExclusions();
                CheckNineCategoryPartition();
                CheckSearchFiltering();
                CheckReviewStorePersistence();
                CheckStageControllerConstructor();
                CheckPresentationMaterialsShaders();
            }
            catch (Exception ex)
            {
                Fail("UnhandledException", ex.ToString());
            }

            string summary = $"pass={_pass}, fail={_fail}";
            if (_fail == 0)
            {
                Debug.Log($"[ART_PREVIEW_CATALOG_SELFCHECK_OK] {summary}");
            }
            else
            {
                Debug.LogError($"[ART_PREVIEW_CATALOG_SELFCHECK_FAIL] {summary}");
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(_fail == 0 ? 0 : 1);
            }
        }

        private static void CheckCatalogCountsAndExclusions()
        {
            var entries = ArtPreviewAssetCatalog.ScanAll();
            Assert(entries != null && entries.Count > 0, "ScanAll 返回非空列表");

            int baseCount = ArtPreviewAssetCatalog.CountBasePackages(entries);
            Assert(baseCount == ExpectedBasePackageCount,
                $"基础 3D 包数 == {ExpectedBasePackageCount}（实际 {baseCount}）");

            int actorCount = 0;
            int envCount = 0;
            int underscoreLeaks = 0;
            int hipolyLeaks = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry == null || entry.IsCombinedMechPreset ||
                    entry.Category == ArtAssetCategory.Combined ||
                    entry.Category == ArtAssetCategory.StepPreview)
                {
                    continue;
                }

                string path = (entry.AssetPath ?? string.Empty).Replace('\\', '/');
                string fileName = Path.GetFileNameWithoutExtension(path);

                if (path.StartsWith("Assets/GameRes/Raw/Actor/", StringComparison.OrdinalIgnoreCase))
                {
                    actorCount++;
                }
                else if (path.StartsWith("Assets/GameRes/Raw/Scenes/Environment/", StringComparison.OrdinalIgnoreCase))
                {
                    envCount++;
                }

                if (path.Contains("/_"))
                {
                    underscoreLeaks++;
                    Debug.LogError($"[ART_PREVIEW_CATALOG_SELFCHECK] /_ 路径泄漏: {path}");
                }

                if (fileName.EndsWith("__hipoly", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith("_hipoly", StringComparison.OrdinalIgnoreCase))
                {
                    hipolyLeaks++;
                    Debug.LogError($"[ART_PREVIEW_CATALOG_SELFCHECK] hipoly 泄漏: {path}");
                }
            }

            Assert(actorCount == ExpectedActorCount,
                $"Actor 基础包数 == {ExpectedActorCount}（实际 {actorCount}）");
            Assert(envCount == ExpectedEnvironmentCount,
                $"Environment 基础包数 == {ExpectedEnvironmentCount}（实际 {envCount}）");
            Assert(underscoreLeaks == 0, $"/_ 目录过滤完整（泄漏数={underscoreLeaks}）");
            Assert(hipolyLeaks == 0, $"__hipoly/_hipoly 过滤完整（泄漏数={hipolyLeaks}）");
        }

        private static void CheckNineCategoryPartition()
        {
            var entries = ArtPreviewAssetCatalog.ScanAll();
            var allTabs = (AssetFilterTab[])Enum.GetValues(typeof(AssetFilterTab));
            Assert(allTabs.Length == ExpectedFilterTabCount,
                $"AssetFilterTab 枚举精确 {ExpectedFilterTabCount} 项（实际 {allTabs.Length}）");

            var nonAllTabs = new List<AssetFilterTab>();
            for (int i = 0; i < allTabs.Length; i++)
            {
                if (allTabs[i] != AssetFilterTab.All)
                {
                    nonAllTabs.Add(allTabs[i]);
                }
            }
            Assert(nonAllTabs.Count == 8, $"非全部页签精确 8 项（实际 {nonAllTabs.Count}）");

            var counts = new Dictionary<AssetFilterTab, int>();
            for (int i = 0; i < nonAllTabs.Count; i++)
            {
                counts[nonAllTabs[i]] = 0;
            }

            int sum = 0;
            int orphans = 0;
            int overlaps = 0;

            for (int e = 0; e < entries.Count; e++)
            {
                var entry = entries[e];
                int matched = 0;
                for (int t = 0; t < nonAllTabs.Count; t++)
                {
                    var tab = nonAllTabs[t];
                    if (ArtPreviewStageController.MatchesFilterTab(entry, tab))
                    {
                        matched++;
                        counts[tab]++;
                        sum++;
                    }
                }

                if (matched == 0)
                {
                    orphans++;
                    Debug.LogError($"[ART_PREVIEW_CATALOG_SELFCHECK] 未落入任何分类: {entry.Category} | {entry.AssetPath}");
                }
                else if (matched > 1)
                {
                    overlaps++;
                    Debug.LogError($"[ART_PREVIEW_CATALOG_SELFCHECK] 重复落入多个分类: {entry.Category} | {entry.AssetPath}");
                }
            }

            var breakdown = new List<string>();
            for (int i = 0; i < nonAllTabs.Count; i++)
            {
                breakdown.Add($"{nonAllTabs[i]}={counts[nonAllTabs[i]]}");
            }
            Debug.Log($"[ART_PREVIEW_CATALOG_SELFCHECK] 分类统计 (total={entries.Count}): {string.Join(", ", breakdown)}");

            Assert(sum == entries.Count,
                $"8 个非全部分类计数之和 == 总列表条数（sum={sum}, total={entries.Count}）");
            Assert(orphans == 0, $"无漏分资产（orphans={orphans}）");
            Assert(overlaps == 0, $"无重分资产（overlaps={overlaps}）");
        }

        private static void CheckSearchFiltering()
        {
            var entries = ArtPreviewAssetCatalog.ScanAll();

            int zhTracked = CountMatches(entries, "履带");
            Assert(zhTracked >= 1, $"中文关键字「履带」命中 >= 1（实际 {zhTracked}）");

            int zhEnv = CountMatches(entries, "环境地标");
            Assert(zhEnv == ExpectedEnvironmentCount,
                $"中文关键字「环境地标」命中 == {ExpectedEnvironmentCount}（实际 {zhEnv}）");

            int zhBoss = CountMatches(entries, "首领");
            Assert(zhBoss >= 1, $"中文关键字「首领」命中 >= 1（实际 {zhBoss}）");

            int idExact = CountMatches(entries, "env_landmark_foundry_blast_furnace_base");
            Assert(idExact == 1,
                $"资产 ID env_landmark_foundry_blast_furnace_base 精确命中 1（实际 {idExact}）");

            int idUpper = CountMatches(entries, "ENV_LANDMARK_FOUNDRY_BLAST_FURNACE_BASE");
            Assert(idUpper == 1, $"大写资产 ID 大小写不敏感命中 1（实际 {idUpper}）");

            int idBossPrefix = CountMatches(entries, "bos_");
            Assert(idBossPrefix >= 1, $"资产 ID 前缀 bos_ 命中 >= 1（实际 {idBossPrefix}）");

            int pathEnv = CountMatches(entries, "Scenes/Environment");
            Assert(pathEnv == ExpectedEnvironmentCount,
                $"路径子串 Scenes/Environment 命中 == {ExpectedEnvironmentCount}（实际 {pathEnv}）");

            int pathComp = CountMatches(entries, "Machine/Components");
            Assert(pathComp >= 1, $"路径子串 Machine/Components 命中 >= 1（实际 {pathComp}）");

            int none = CountMatches(entries, "__no_such_asset_keyword_9f2a__");
            Assert(none == 0, $"不存在关键字命中 == 0（实际 {none}）");
        }

        private static void CheckReviewStorePersistence()
        {
            string formalPath = ArtPreviewReviewStore.DefaultFilePath;
            bool formalExistedBefore = File.Exists(formalPath);
            long formalLenBefore = formalExistedBefore ? new FileInfo(formalPath).Length : -1L;
            DateTime formalWriteBefore = formalExistedBefore ? File.GetLastWriteTimeUtc(formalPath) : DateTime.MinValue;

            Assert(formalPath.Replace('\\', '/').EndsWith("Assets/GameRes/Art/Production~/hub/art_review_decisions.json", StringComparison.OrdinalIgnoreCase),
                $"默认审查文件路径正确: {formalPath}");
            Assert(!string.Equals(Path.GetFileName(formalPath), "index.json", StringComparison.OrdinalIgnoreCase),
                "默认审查文件绝非 hub/index.json");

            string tempPath = Path.GetFullPath(TempReviewFilePath);
            string tempDir = Path.GetDirectoryName(tempPath);
            if (!string.IsNullOrEmpty(tempDir) && !Directory.Exists(tempDir))
            {
                Directory.CreateDirectory(tempDir);
            }
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            try
            {
                const string assetA = "Assets/GameRes/Raw/Scenes/Environment/env_landmark_foundry_blast_furnace_base/env_landmark_foundry_blast_furnace_base.prefab";
                const string assetB = "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab";
                const string assetC = "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_foundry_core_body/bos_foundry_core_body.prefab";

                var writer = new ArtPreviewReviewStore(tempPath);
                writer.Load();
                writer.SetDecision(assetA, ArtReviewStatus.Pass, "轮廓清晰，接地准确");
                writer.SetDecision(assetB, ArtReviewStatus.MinorFix, "履带高光偏强");
                writer.SetDecision(assetC, ArtReviewStatus.Rebake, "需要重拼外装甲");
                Assert(writer.Count == 3, $"写入 3 条记录（实际 {writer.Count}）");
                Assert(File.Exists(tempPath), "临时审查 JSON 已落盘");

                var reloaded = new ArtPreviewReviewStore(tempPath);
                reloaded.Load();
                Assert(reloaded.Count == 3, $"重载后记录数 == 3（实际 {reloaded.Count}）");
                Assert(reloaded.GetStatus(assetA) == ArtReviewStatus.Pass && reloaded.GetBadge(assetA) == "[通过]" &&
                       reloaded.GetNote(assetA) == "轮廓清晰，接地准确", "assetA Pass 回显一致");
                Assert(reloaded.GetStatus(assetB) == ArtReviewStatus.MinorFix && reloaded.GetBadge(assetB) == "[小修]" &&
                       reloaded.GetNote(assetB) == "履带高光偏强", "assetB MinorFix 回显一致");
                Assert(reloaded.GetStatus(assetC) == ArtReviewStatus.Rebake && reloaded.GetBadge(assetC) == "[待重拼]" &&
                       reloaded.GetNote(assetC) == "需要重拼外装甲", "assetC Rebake 回显一致");

                reloaded.SetDecision(assetB, ArtReviewStatus.Pass, "高光已压回正常范围");
                var afterUpdate = new ArtPreviewReviewStore(tempPath);
                afterUpdate.Load();
                Assert(afterUpdate.GetStatus(assetB) == ArtReviewStatus.Pass &&
                       afterUpdate.GetNote(assetB) == "高光已压回正常范围", "assetB 更新并重载一致");

                afterUpdate.Clear(assetC);
                var afterClear = new ArtPreviewReviewStore(tempPath);
                afterClear.Load();
                Assert(afterClear.Count == 2, $"清除后记录数 == 2（实际 {afterClear.Count}）");
                Assert(afterClear.GetStatus(assetC) == ArtReviewStatus.None &&
                       string.IsNullOrEmpty(afterClear.GetBadge(assetC)), "assetC 已清除");
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }

            bool formalExistedAfter = File.Exists(formalPath);
            long formalLenAfter = formalExistedAfter ? new FileInfo(formalPath).Length : -1L;
            DateTime formalWriteAfter = formalExistedAfter ? File.GetLastWriteTimeUtc(formalPath) : DateTime.MinValue;
            Assert(formalExistedBefore == formalExistedAfter &&
                   formalLenBefore == formalLenAfter &&
                   formalWriteBefore == formalWriteAfter,
                "正式 art_review_decisions.json 未被自检污染");
        }

        private static void CheckStageControllerConstructor()
        {
            GameObject tempGo = null;
            try
            {
                tempGo = new GameObject("__ArtPreviewStageControllerCtorCheck")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                tempGo.SetActive(false);

                var ctrl = tempGo.AddComponent<ArtPreviewStageController>();
                Assert(ctrl != null, "ArtPreviewStageController 构造期（AddComponent）未抛异常");
            }
            catch (Exception ex)
            {
                Fail("ArtPreviewStageController 构造期（AddComponent）未抛异常", ex.Message);
            }
            finally
            {
                if (tempGo != null)
                {
                    UnityEngine.Object.DestroyImmediate(tempGo);
                }
            }
        }

        private static void CheckPresentationMaterialsShaders()
        {
            Shader lit = PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
            Shader unlit = PresentationMaterials.FindShader(PresentationMaterialUse.Unlit);
            Assert(lit != null, $"PresentationMaterials.FindShader(Lit) 返回有效 Shader（{lit?.name}）");
            Assert(unlit != null, $"PresentationMaterials.FindShader(Unlit) 返回有效 Shader（{unlit?.name}）");
        }

        private static int CountMatches(IReadOnlyList<ArtPreviewEntry> entries, string query)
        {
            int count = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (ArtPreviewAssetCatalog.MatchesSearch(entries[i], query))
                {
                    count++;
                }
            }
            return count;
        }

        private static void Assert(bool condition, string label)
        {
            if (condition)
            {
                _pass++;
                Debug.Log($"[PASS] {label}");
            }
            else
            {
                Fail(label, "assertion failed");
            }
        }

        private static void Fail(string label, string detail)
        {
            _fail++;
            Debug.LogError($"[FAIL] {label}: {detail}");
        }
    }
}
