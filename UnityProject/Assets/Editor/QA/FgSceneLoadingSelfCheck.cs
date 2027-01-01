using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BinGames.EditorTools;
using GameLogic.Campaign;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Stage;
using GameLogic.UI.Kit;
using GameLogic.View.Presentation.Art;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// 场景与切区异步加载进度条自动化自检：
    /// 1. UiToolkitLayoutProbe 四分辨率布局探针（SceneLoadingScreen + 压测超长文本 + USS 禁令检查）；
    /// 2. 全部 21 条 ui.loading.* 本地化文本键中英双语零缺失验证；
    /// 3. 进度单调递增不倒退、Order=30250 最高层级、模态推入与释放、零圆角直角玻璃与 UXML 零硬编码中文检查；
    /// 4. 只读查询接口安全兜底与旧同步 StartHomeValley 路径零回归。
    /// </summary>
    public static class FgSceneLoadingSelfCheck
    {
        private const string UxmlPath = "Assets/GameRes/Raw/UI/UiKit/SceneLoadingScreen.uxml";
        private const string UssPath = "Assets/GameRes/Raw/UI/UiKit/SceneLoadingScreenStyle.uss";

        private static readonly string[] RequiredKeys =
        {
            "ui.loading.brand",
            "ui.loading.title.new_home",
            "ui.loading.title.new_sandbox",
            "ui.loading.title.resume",
            "ui.loading.title.reload",
            "ui.loading.title.home",
            "ui.loading.title.site",
            "ui.loading.title.interior",
            "ui.loading.stage.init",
            "ui.loading.stage.save",
            "ui.loading.stage.assets",
            "ui.loading.stage.world",
            "ui.loading.stage.terrain",
            "ui.loading.stage.models",
            "ui.loading.stage.finalize",
            "ui.loading.stage.ready",
            "ui.loading.detail.assets",
            "ui.loading.detail.terrain",
            "ui.loading.detail.models",
            "ui.loading.detail.switching",
            "ui.loading.detail.timeout_continue",
        };

        private static StringBuilder _report;
        private static int _pass;
        private static int _fail;

        [MenuItem("QA/场景加载进度条自检")]
        public static void RunFromMenu() => RunBatch();

        public static void RunBatch()
        {
            var report = new StringBuilder();
            int fail = Run(report);
            report.AppendLine(fail == 0 ? "全部通过" : $"失败 {fail} 项");
            Debug.Log(report.ToString());
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(fail == 0 ? 0 : 1);
            }
        }

        public static int Run(StringBuilder report)
        {
            _report = report ?? new StringBuilder();
            _pass = 0;
            _fail = 0;
            _report.AppendLine("\n[场景加载进度条自检] 四分辨率布局 + 21 键双语本地化 + 单调进度与模态 + 直角玻璃 + 同步零回归");

            GameObject hostGo = null;
            string prevSaveDir = CampaignSaveService.SaveDirectoryOverrideForTests;
            string tempDir = Path.Combine(Application.dataPath, "..", "Temp", "SceneLoadingCheck_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                CampaignSaveService.SaveDirectoryOverrideForTests = tempDir;

                // ── L1: 四分辨率 UI Toolkit 布局探针 + 压测超长文案 ──
                string probeResult = UiToolkitLayoutProbe.Probe(
                    UxmlPath,
                    "LoadingCard",
                    stressFill: true,
                    prepare: root =>
                    {
                        SceneLoadingScreenUIToolkit.HideImmediate();
                        if (hostGo != null)
                        {
                            Object.DestroyImmediate(hostGo);
                            hostGo = null;
                        }
                        var go = new GameObject("__SceneLoadingSelfCheckHost") { hideFlags = HideFlags.HideAndDontSave };
                        hostGo = go;
                        var ctrl = go.AddComponent<SceneLoadingScreenUIToolkit>();
                        ctrl.BindView(root.parent ?? root);
                        SceneLoadingScreenUIToolkit.Show(
                            GameText.Get("ui.loading.title.new_home"),
                            GameText.Get("ui.loading.stage.terrain"),
                            GameText.Format("ui.loading.detail.terrain", "12", "25"),
                            0.48f);
                    });
                Expect(probeResult.StartsWith("PASS", StringComparison.Ordinal),
                    "L1 四分辨率 UI Toolkit 布局探针（LoadingCard + USS 规范 + 超长文本）",
                    probeResult);

                if (hostGo != null)
                {
                    SceneLoadingScreenUIToolkit.HideImmediate();
                    Object.DestroyImmediate(hostGo);
                    hostGo = null;
                }

                // ── L2: 全部 21 条 ui.loading.* 键中英双语零缺失 ──
                int missingZh = 0;
                int missingEn = 0;
                string firstMissing = string.Empty;
                foreach (string key in RequiredKeys)
                {
                    string zh = GameText.Get(key, GameLanguage.ZhCn);
                    string en = GameText.Get(key, GameLanguage.En);
                    if (string.IsNullOrEmpty(zh) || GameText.ContainsMarker(zh))
                    {
                        missingZh++;
                        if (string.IsNullOrEmpty(firstMissing)) firstMissing = key + "(zh)";
                    }
                    if (string.IsNullOrEmpty(en) || GameText.ContainsMarker(en))
                    {
                        missingEn++;
                        if (string.IsNullOrEmpty(firstMissing)) firstMissing = key + "(en)";
                    }
                }
                Expect(missingZh == 0 && missingEn == 0,
                    $"L2 全部 {RequiredKeys.Length} 条 ui.loading.* 本地化文本键中英双语零缺失",
                    $"missingZh={missingZh} missingEn={missingEn} first={firstMissing}");

                // ── L3: 最高层级、单调进度不倒退与模态成对推入/释放 ──
                Expect(SceneLoadingScreenUIToolkit.Order == 30250 && SceneLoadingScreenUIToolkit.Order > UiKitOverlayUIToolkit.Order,
                    "L3 加载屏层级 Order=30250 严格高于全部游戏面板与浮层(30200)",
                    $"order={SceneLoadingScreenUIToolkit.Order} overlay={UiKitOverlayUIToolkit.Order}");

                var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(UxmlPath);
                var testRoot = tree != null ? tree.CloneTree() : null;
                hostGo = new GameObject("__SceneLoadingBehaviorHost") { hideFlags = HideFlags.HideAndDontSave };
                var panel = hostGo.AddComponent<SceneLoadingScreenUIToolkit>();
                if (testRoot != null)
                {
                    panel.BindView(testRoot);
                }

                bool modalBefore = InputRouter.ModalUiOpen;
                SceneLoadingScreenUIToolkit.Show(
                    GameText.Get("ui.loading.title.resume"),
                    GameText.Get("ui.loading.stage.save"),
                    string.Empty,
                    0.12f);
                bool shownAndModal = SceneLoadingScreenUIToolkit.IsShowing && panel.PanelVisible && InputRouter.ModalUiOpen;

                SceneLoadingScreenUIToolkit.Report(0.45f, GameText.Get("ui.loading.stage.terrain"), GameText.Format("ui.loading.detail.terrain", "10", "25"));
                float afterAdvance = panel.TargetProgress;
                SceneLoadingScreenUIToolkit.Report(0.18f, null, null); // 刻意传更低值验证绝不倒退
                float afterLower = panel.TargetProgress;
                SceneLoadingScreenUIToolkit.Report(0.92f, GameText.Get("ui.loading.stage.models"), null);
                float afterHigh = panel.TargetProgress;

                SceneLoadingScreenUIToolkit.HideImmediate();
                bool hiddenAndReleased = !SceneLoadingScreenUIToolkit.IsShowing && !panel.PanelVisible && InputRouter.ModalUiOpen == modalBefore;
                Expect(shownAndModal && afterAdvance >= 0.449f && afterLower >= afterAdvance && afterHigh >= 0.919f && hiddenAndReleased,
                    "L4 单调进度防倒退、显示/隐藏与 InputRouter 模态成对释放",
                    $"shown={shownAndModal} p1={afterAdvance:0.00} pLow={afterLower:0.00} pHigh={afterHigh:0.00} hidden={hiddenAndReleased}");

                Object.DestroyImmediate(hostGo);
                hostGo = null;

                // ── L5: 直角玻璃零圆角 + UXML 零硬编码中文与内联样式 ──
                string uxmlText = File.ReadAllText(UxmlPath);
                string ussText = File.ReadAllText(UssPath);
                bool uxmlNoCjk = !Regex.IsMatch(uxmlText, @"[\u4e00-\u9fff]");
                bool uxmlNoInline = uxmlText.IndexOf("style=", StringComparison.OrdinalIgnoreCase) < 0;
                bool ussSharpCorners = true;
                foreach (Match rm in Regex.Matches(ussText, @"border-radius\s*:\s*([^;]+);"))
                {
                    string val = rm.Groups[1].Value.Trim();
                    if (!string.Equals(val, "0", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(val, "0px", StringComparison.OrdinalIgnoreCase))
                    {
                        ussSharpCorners = false;
                        break;
                    }
                }
                Expect(uxmlNoCjk && uxmlNoInline && ussSharpCorners,
                    "L5 UXML 零硬编码中文/内联 style 且 USS 严格零圆角直角玻璃",
                    $"noCjk={uxmlNoCjk} noInline={uxmlNoInline} sharp={ussSharpCorners}");

                // ── L6: 只读加载进度接口兜底 + 同步开局路径与入口签名零回归 ──
                ArtViewFactory.GetDressProgress(out int artTotal, out int artActive, out int artPending, out int artFallback);
                bool artSafe = artTotal == artActive + artPending + artFallback;
                bool terrainReady = WorldPlanetView.GetInitialTerrainWarmupProgress(null, new GridCell(0, 0), out int chunkReady, out int chunkTarget);

                string homeTitle = WorldLoadingPipeline.TitleForSite(HomeValleyLayout.RegionId);
                string cityTitle = WorldLoadingPipeline.TitleForSite(FracturedCityLayout.RegionId);
                string interiorTitle = WorldLoadingPipeline.TitleForSite("relay_hall");
                bool titlesValid = !string.IsNullOrEmpty(homeTitle) && !GameText.ContainsMarker(homeTitle)
                    && !string.IsNullOrEmpty(cityTitle) && !GameText.ContainsMarker(cityTitle)
                    && !string.IsNullOrEmpty(interiorTitle) && !GameText.ContainsMarker(interiorTitle);

                // 核验既有同步入口签名保持完好，不破坏老自检调用约定
                Type grType = typeof(GameRoot);
                bool syncApiIntact = grType.GetMethod(nameof(GameRoot.StartHomeValley), Type.EmptyTypes) != null
                    && grType.GetMethod(nameof(GameRoot.ResumeCampaign), Type.EmptyTypes) != null
                    && grType.GetMethod(nameof(GameRoot.QuickLoad), Type.EmptyTypes) != null
                    && grType.GetMethod(nameof(GameRoot.ReloadFrom), new[] { typeof(int) }) != null;

                // 编辑模式标准同步开局链路（不触发 Play 专属 DontDestroyOnLoad）
                CampaignState state = CampaignState.CreateNew("loading_sync_check", "Standard", 20270101);
                CampaignFgStateDomains.EnsureAll(state);
                MachineRegistry.ResetForNewCampaign();
                CampaignSession.Set(97, state);
                HomeValleyController home = WorldSimulation.LoadHome(resume: false);
                bool observed = home != null && home.IsLoaded && WorldView.Observe(home.SiteId);
                bool syncLoaded = observed && WorldSimulation.Home != null && WorldSimulation.Home.IsLoaded && !WorldLoadingPipeline.IsLoading;
                Expect(artSafe && chunkReady >= 0 && chunkTarget >= 0 && titlesValid && syncApiIntact && syncLoaded,
                    "L6 只读进度查询/场景标题合法且同步开局链路与旧入口签名零回归",
                    $"artSafe={artSafe} chunks={chunkReady}/{chunkTarget} ready={terrainReady} titles={titlesValid} api={syncApiIntact} syncLoaded={syncLoaded}");
            }
            catch (Exception e)
            {
                _fail++;
                _report.AppendLine($"  ✗ 自检异常：{e}");
            }
            finally
            {
                SceneLoadingScreenUIToolkit.HideImmediate();
                if (hostGo != null)
                {
                    Object.DestroyImmediate(hostGo);
                }
                WorldSimulation.UnloadAll();
                WorldView.Reset();
                MachineRegistry.ResetForNewCampaign();
                CampaignSession.Clear();
                GameClock.ResetSession();
                CampaignSaveService.SaveDirectoryOverrideForTests = prevSaveDir;
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch (Exception)
                {
                    // 临时目录清理失败忽略
                }
            }

            _report.AppendLine($"[场景加载进度条自检] 完成：通过 {_pass} / 失败 {_fail}");
            return _fail;
        }

        private static void Expect(bool ok, string label, string detail = null)
        {
            if (ok)
            {
                _pass++;
                _report.AppendLine($"  ✓ {label}");
            }
            else
            {
                _fail++;
                _report.AppendLine($"  ✗ {label}" + (string.IsNullOrEmpty(detail) ? string.Empty : $" -> {detail}"));
            }
        }
    }
}
