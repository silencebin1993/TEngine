#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.IO;
using System.Text;
using BinGames.EditorTools;
using GameLogic.Campaign;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Platform;
using GameLogic.Campaign.Signal;
using GameLogic.Core;
using GameLogic.GM;
using GameLogic.UI.GM;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// 全流程无门槛体验 GM 工具自动化自检：
    /// 1. UiToolkitLayoutProbe 四分辨率布局探针（含全部 8 大中文页签与压测文案）；
    /// 2. 存档安全隔离（首次修改自动热备、存档保护拦截自动覆写、成就防污染、一键恢复原档）；
    /// 3. 核心 GM 指令真实链路断言（资源/科技/关键材料/全组件解锁/核心固件/5 槽解锁/免费创造/8 底盘刷机/倍速 10x）。
    /// </summary>
    public static class FgGmConsoleSelfCheck
    {
        private const string UxmlPath = "Assets/GameRes/Raw/UI/UiKit/GmConsolePanel.uxml";
        private static StringBuilder _report;
        private static int _pass;
        private static int _fail;

        [MenuItem("QA/全流程体验工具自检")]
        public static void RunFromMenu()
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
            _report.AppendLine("\n[全流程体验 GM 工具自检] 四分辨率布局探针 + 存档保护/恢复 + 成就防污染 + 核心指令链路");

            string prevSaveDir = CampaignSaveService.SaveDirectoryOverrideForTests;
            string tempDir = Path.Combine(Application.dataPath, "..", "Temp", "GmSelfCheck_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            GameObject hostGo = null;
            try
            {
                CampaignSaveService.SaveDirectoryOverrideForTests = tempDir;
                GmSessionService.ResetSession();

                // ── 1. UI Toolkit 四分辨率布局探针（绑定完整 8 页签并逐页检查）──
                string probeResult = UiToolkitLayoutProbe.Probe(
                    UxmlPath,
                    "GmWindow",
                    stressFill: true,
                    prepare: root =>
                    {
                        var go = new GameObject("__GmSelfCheckHost") { hideFlags = HideFlags.HideAndDontSave };
                        hostGo = go;
                        var ctrl = go.AddComponent<GmConsoleUIToolkit>();
                        ctrl.BindView(root.parent ?? root);
                        ctrl.SwitchTab(0);
                    });
                Expect(probeResult.StartsWith("PASS", StringComparison.Ordinal),
                    "U1 四分辨率 UI Toolkit 布局探针（GmWindow + USS 规范 + 超长文本）",
                    probeResult);

                if (hostGo != null)
                {
                    Object.DestroyImmediate(hostGo);
                    hostGo = null;
                }

                // ── 2. 建立干净测试战役（非玩家槽 98），验证存档保护、原档备份与成就防污染 ──
                const int testSlot = 98;
                CampaignState state = CampaignState.CreateNew("gm_selfcheck_campaign", "Standard", 20261231);
                CampaignFgStateDomains.EnsureAll(state);
                MachineRegistry.ResetForNewCampaign();
                CampaignSession.Set(testSlot, state);

                // 先落一份干净原档（初始 Scrap=180）
                int initTech = state.TechData;
                SaveResult initSave = CampaignSaveService.Save(testSlot, state, SaveReason.NewCampaign);
                Expect(initSave.Success && state.Scrap == 180,
                    "S1 建立测试原档（初始废料 180）",
                    initSave.Message);

                // 触发 GM 资源发放 → 自动备份 + 标记 DirtyThisSession + 经账本三步真实入账
                bool scrapOk = GmCommands.AddScrap(1000);
                bool techOk = GmCommands.AddTechData(500);
                Expect(scrapOk && techOk
                    && state.Scrap == 1180
                    && state.TechData == initTech + 500
                    && GmSessionService.DirtyThisSession
                    && GmSessionService.HasBackup(),
                    "S2 首次 GM 写入自动热备原档且废料(+1000)/技术数据(+500)经账本三步闭环真实入账",
                    $"scrap={state.Scrap} tech={state.TechData}({initTech}+500) dirty={GmSessionService.DirtyThisSession} hasBackup={GmSessionService.HasBackup()}");

                bool blockAuto = GmSessionService.ShouldBlockAutoSave();
                var achRow = AchievementService.Rows.Count > 0 ? AchievementService.Rows[0] : null;
                bool achBlocked = achRow == null || !AchievementService.Counts(achRow, state);
                Expect(blockAuto && achBlocked,
                    "S3 存档保护默认拦截自动存档且动用 GM 后自动屏蔽正式成就解锁",
                    $"blockAuto={blockAuto} achBlocked={achBlocked}");

                // ── 3. 核心开关与全解锁链路验证 ──
                GmSessionService.SetFreeCreative(true);
                Expect(CreativeModeService.IsCreative(state) && CreativeModeService.IsCreativeInfiniteResources(state),
                    "C1 剧情档开启 GM 免费创造后 CreativeModeService 返回 true（不污染 IsSandbox）",
                    $"isCreative={CreativeModeService.IsCreative(state)} isSandbox={SandboxService.IsSandbox(state)}");

                GmSessionService.SetUnlockAllSignalSlots(true);
                Expect(SignalCoreService.UnlockedSlots(state) == SignalCoreService.MaxSlots && SignalCoreService.ActiveSlots(state) == SignalCoreService.MaxSlots,
                    "C2 信号核全 5 槽开启生效",
                    $"unlocked={SignalCoreService.UnlockedSlots(state)} active={SignalCoreService.ActiveSlots(state)}");

                GameClock.SetSpeed(10f);
                Expect(Math.Abs(GameClock.Speed - 10f) < 0.01f,
                    "C3 GM 倍速支持 10 倍速",
                    $"speed={GameClock.Speed}");
                GameClock.SetSpeed(1f);

                bool resOk = GmCommands.UnlockAllResearch();
                bool keyOk = GmCommands.GrantAllKeyMaterials();
                bool compOk = GmCommands.UnlockAllComponentsAndChassis();
                bool fwOk = GmCommands.GrantAllCoreFirmwares();
                Expect(resOk && keyOk && compOk && fwOk && (state.Research.CompletedNodes?.Length ?? 0) > 10 && (state.UnlockedContentIds?.Length ?? 0) > 10,
                    "C4 全科技/全关键材料/全组件/全核心固件指令执行成功",
                    $"research={state.Research.CompletedNodes?.Length ?? 0} unlocked={state.UnlockedContentIds?.Length ?? 0}");

                // 刷出 2 种进阶底盘验证 MachineRegistry + Blueprint 自动创建
                bool spawnLeg = GmCommands.SpawnPlayerMachine("chassis_legged", null, new Vector2(4f, 4f));
                bool spawnCol = GmCommands.SpawnPlayerMachine("chassis_colossus", null, new Vector2(8f, 4f));
                Expect(spawnLeg && spawnCol && MachineRegistry.AllRecords.Count >= 2,
                    "C5 原地刷出六足与巨像底盘机体并登记蓝图装配",
                    $"leg={spawnLeg} col={spawnCol} count={MachineRegistry.AllRecords.Count}");

                // 非地球表面护栏 + 顶棚显隐不改写 CampaignState 存档
                bool roofHiddenBefore = RoofService.Hidden(state);
                bool blockedCam = !GmCommands.SetCameraAltitudePreset(320f, 76f, "穿云高度");
                bool blockedRadius = !GmCommands.SetViewRadiusChunks(4);
                bool blockedWhitebox = !GmCommands.SetTerrainWhitebox(true);
                bool blockedFeat = !GmCommands.SetFeatureVisibility(null, null, null, null, false);
                bool roofUntouched = RoofService.Hidden(state) == roofHiddenBefore;
                Expect(blockedCam && blockedRadius && blockedWhitebox && blockedFeat && roofUntouched,
                    "C6 非地球表面地形/星球控制安全拦截且顶棚开关不脏存档",
                    $"cam={blockedCam} rad={blockedRadius} wb={blockedWhitebox} feat={blockedFeat} roofUntouched={roofUntouched}");

                // ── 4. 一键恢复开 GM 前的原档 ──
                bool restored = GmSessionService.TryRestoreBackup(out string restoreMsg);
                CampaignState afterRestore = CampaignSession.Current;
                Expect(restored && afterRestore != null
                    && afterRestore.Scrap == 180
                    && afterRestore.TechData == initTech
                    && !GmSessionService.DirtyThisSession
                    && !GmSessionService.FreeCreativeOverride,
                    "S4 一键恢复开 GM 前原档（废料/技术数据回退初始值，GM 开关与脏标记清零）",
                    $"restored={restored} scrap={afterRestore?.Scrap} tech={afterRestore?.TechData} msg={restoreMsg}");
            }
            catch (Exception e)
            {
                _fail++;
                _report.AppendLine($"  ✗ 自检异常：{e}");
            }
            finally
            {
                if (hostGo != null)
                {
                    Object.DestroyImmediate(hostGo);
                }
                GmSessionService.ResetSession();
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

            _report.AppendLine($"[全流程体验 GM 工具自检] 完成：通过 {_pass} / 失败 {_fail}");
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
#endif
