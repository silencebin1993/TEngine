using System;
using System.Collections.Generic;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.EditorTools;
using GameLogic.View.Presentation;
using GameLogic.View.Presentation.Art;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BinGames.EditorTools.QA
{
    /// <summary>
    /// 正式场景真模加载竞态与占位清理回归自检：
    /// 1) 首次进入战役（OnEnable → Rebuild(Reload)）与切区（Rebuild(SiteSwitch)）不递增全局世代、不截杀在飞异步 DressAsync；
    /// 2) 全部家园初始建筑与初始机器（erc_001/erc_002）完成装配后 Status == "Active" 且 Fallback == 0；
    /// 3) 真正切换战役/退出时仍完整递增世代并清场；
    /// 4) 异步中途显式 BumpWorldGeneration 不复活、待补装队列可在后续 ReconcileUndressed() 中自愈。
    /// </summary>
    public static class FgFormalArtIntegrationSelfCheck
    {
        private const string ReportPrefix = "[FgFormalArtIntegrationSelfCheck]";
        private const float Dt = 1f / 60f;

        [MenuItem("QA/正式场景真模接入与竞态自检")]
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

            void Expect(bool cond, string label)
            {
                checks++;
                if (cond)
                {
                    Debug.Log($"{ReportPrefix} ✓ {label}");
                }
                else
                {
                    failures.Add(label);
                    Debug.LogError($"{ReportPrefix} ✗ {label}");
                }
            }

            try
            {
                TestFirstEntryAndSiteSwitchDoNotKillInFlight(Expect);
                TestHomeValleyInitialEntitiesAllActive(Expect);
                TestBlackBoxBeaconHiddenWhenDressed(Expect);
            }
            catch (Exception ex)
            {
                failures.Add($"未捕获异常: {ex}");
                Debug.LogException(ex);
            }
            finally
            {
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
                PresentationHost.UnregisterAll();
                PresentationFeatureRegistry.ResetToDefaults();
                PresentationHost.DestroyRoot();
            }

            bool ok = failures.Count == 0;
            Debug.Log(ok
                ? $"{ReportPrefix} 全部通过：checks={checks}, passed={checks}, failed=0"
                : $"{ReportPrefix} 存在失败：checks={checks}, passed={checks - failures.Count}, failed={failures.Count}");
            if (exitOnFinish)
            {
                EditorApplication.Exit(ok ? 0 : 1);
            }
            return ok;
        }

        private static void TestFirstEntryAndSiteSwitchDoNotKillInFlight(Action<bool, string> expect)
        {
            var source = new EditorArtAssetSource();
            var gate = new UniTaskCompletionSource();
            source.AsyncHook = loc => loc == ArtContentMap.Location ? gate.Task : UniTask.CompletedTask;

            var artMod = new PresentationArtModule();
            var testCampaign = new CampaignState { CampaignId = "qa_art_race_1" };
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "QA_Race_Machine_erc_001";

            try
            {
                CampaignSession.Set(0, testCampaign);
                ArtViewFactory.ClearAll();
                ArtViewFactory.SetAssetSource(source);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);
                PresentationHost.Register(artMod);

                int gen0 = ArtViewFactory.WorldGeneration;
                UniTask<ArtInstanceHandle> dressTask = ArtViewFactory.DressAsync(
                    go, "machine", HomeValleyLayout.Erc001ChassisId, ArtAnchorLayout.UnitCapsule);

                // 模拟首次进世界触发 Reload，以及切观察地点触发 SiteSwitch。
                PresentationHost.RequestRebuild(RebuildReason.Reload);
                PresentationHost.Tick(PresentationHostBridge.BuildFrame(Dt, Dt, inWorld: true));
                int genAfterFirstReload = ArtViewFactory.WorldGeneration;
                expect(genAfterFirstReload == gen0,
                    $"首次进入战役 Reload 不递增全局世代（{gen0} -> {genAfterFirstReload}）");

                PresentationHost.RequestRebuild(RebuildReason.SiteSwitch);
                PresentationHost.Tick(PresentationHostBridge.BuildFrame(Dt, Dt, inWorld: true));
                int genAfterSiteSwitch = ArtViewFactory.WorldGeneration;
                expect(genAfterSiteSwitch == gen0,
                    $"SiteSwitch 不递增全局世代（{gen0} -> {genAfterSiteSwitch}）");

                gate.TrySetResult();
                ArtInstanceHandle handle = dressTask.GetAwaiter().GetResult();
                expect(handle != null && handle.HasActiveArt && ArtViewFactory.HasActiveVisual(go),
                    "在飞初始 DressAsync 在首次 Reload + SiteSwitch 后仍成功装配为真 3D 模型");

                // 真正切换战役会话：仍须递增全局世代并清场。
                var nextCampaign = new CampaignState { CampaignId = "qa_art_race_2" };
                CampaignSession.Set(0, nextCampaign);
                PresentationHost.RequestRebuild(RebuildReason.Reload);
                PresentationHost.Tick(PresentationHostBridge.BuildFrame(Dt, Dt, inWorld: true));
                expect(ArtViewFactory.WorldGeneration == gen0 + 1,
                    $"切换战役会话 Reload 正常递增世代（{gen0} -> {ArtViewFactory.WorldGeneration}）");

                // 显式 BumpWorldGeneration 打断在飞加载：当帧绝不复活，后续 ReconcileUndressed 可自愈补装。
                var gate2 = new UniTaskCompletionSource();
                source.AsyncHook = loc => loc == "mch_player_wheeled_base" ? gate2.Task : UniTask.CompletedTask;
                GameObject retryGo = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                retryGo.name = "QA_Retry_Machine";
                try
                {
                    ArtViewFactory.Undress(retryGo);
                    UniTask<ArtInstanceHandle> interrupted = ArtViewFactory.DressAsync(
                        retryGo, "machine", HomeValleyLayout.Erc001ChassisId, ArtAnchorLayout.UnitCapsule);
                    ArtViewFactory.BumpWorldGeneration();
                    gate2.TrySetResult();
                    ArtInstanceHandle aborted = interrupted.GetAwaiter().GetResult();
                    expect(aborted == null && retryGo.transform.Find(ArtViewFactory.AnchorName) == null,
                        "显式 BumpWorldGeneration 保持异步不复活、零残留锚点");
                    expect(ArtViewFactory.PendingRetryCount > 0,
                        $"被世代打断的存活目标自动进入待补装队列（count={ArtViewFactory.PendingRetryCount}）");

                    source.AsyncHook = null;
                    int dispatched = ArtViewFactory.ReconcileUndressed();
                    expect(dispatched > 0 && ArtViewFactory.HasActiveVisual(retryGo),
                        $"ReconcileUndressed 幂等补装后目标恢复为真 3D 模型（dispatched={dispatched}）");
                }
                finally
                {
                    ArtViewFactory.Undress(retryGo);
                    Object.DestroyImmediate(retryGo);
                }
            }
            finally
            {
                source.ClearOverrides();
                PresentationHost.Unregister(artMod);
                ArtViewFactory.Undress(go);
                Object.DestroyImmediate(go);
                CampaignSession.Clear();
                ArtViewFactory.ResetOverrides();
            }
        }

        private static void TestHomeValleyInitialEntitiesAllActive(Action<bool, string> expect)
        {
            var source = new EditorArtAssetSource();
            var artMod = new PresentationArtModule();

            try
            {
                ArtViewFactory.ClearAll();
                ArtViewFactory.SetAssetSource(source);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

                PresentationSimHash.Run(
                    seed: 20261231,
                    steps: 5,
                    featuresOn: true,
                    modules: new IPresentationModule[] { artMod },
                    inWorld: () =>
                    {
                        for (int i = 0; i < 6; i++)
                        {
                            PresentationHostBridge.TickManual(Dt, Dt);
                        }

                        var records = ArtViewFactory.Records;
                        int total = 0;
                        int active = 0;
                        int fallback = 0;
                        int pending = 0;
                        var badDetails = new List<string>();

                        for (int i = 0; i < records.Count; i++)
                        {
                            ArtViewFactory.DiagnosticRecord r = records[i];
                            if (r == null || r.Target == null)
                            {
                                continue;
                            }
                            total++;
                            if (r.Status == "Active")
                            {
                                active++;
                            }
                            else if (r.Status == "Fallback")
                            {
                                fallback++;
                                badDetails.Add($"{r.EntityName}({r.ContentId}):{r.ReasonCode}/{r.Detail}");
                            }
                            else
                            {
                                pending++;
                                badDetails.Add($"{r.EntityName}({r.ContentId}):{r.Status}");
                            }
                        }

                        expect(total > 0, $"家园初始场景已登记正式美术诊断记录（total={total}, active={active}, fallback={fallback}, pending={pending}）");
                        expect(fallback == 0 && pending == 0 && active == total,
                            badDetails.Count == 0
                                ? $"家园全部初始建筑/机器/残骸/靶标/地面物均已 Active（{active}/{total}）"
                                : $"存在未完成或回退实体: {string.Join("; ", badDetails)}");
                    });
            }
            finally
            {
                source.ClearOverrides();
                ArtViewFactory.ClearAll();
                ArtViewFactory.ResetOverrides();
            }
        }

        private static void TestBlackBoxBeaconHiddenWhenDressed(Action<bool, string> expect)
        {
            var source = new EditorArtAssetSource();
            var loot = new GameLogic.View.GroundLootVisuals();
            var root = new GameObject("QA_LootRoot");
            try
            {
                ArtViewFactory.ClearAll();
                ArtViewFactory.SetAssetSource(source);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);

                var state = new CampaignState
                {
                    CampaignId = "qa_loot_beacon",
                    RegionQuestItems = new[]
                    {
                        new RegionQuestItemRecord
                        {
                            SalvageInstanceId = "bb_qa_1",
                            ContentId = BlackBoxService.ContentId,
                            RegionId = HomeValleyLayout.RegionId,
                            State = RegionQuestItemState.OnGround,
                            Position = new Vector2(1f, 2f),
                        }
                    }
                };
                loot.Sync(state, HomeValleyLayout.RegionId, root.transform, includeGround: false);
                Transform boxTr = root.transform.Find("LootBlackBox_bb_qa_1");
                Transform beaconTr = boxTr != null ? boxTr.Find("LootBlackBox_bb_qa_1_Beacon") : null;
                Renderer beaconRenderer = beaconTr != null ? beaconTr.GetComponent<Renderer>() : null;
                expect(boxTr != null && beaconRenderer != null, "黑匣子及占位 _Beacon 子球已创建");
                expect(beaconRenderer != null && !beaconRenderer.enabled, "黑匣子真模装配后临时 _Beacon 球已自动隐藏");
            }
            finally
            {
                loot.Clear();
                Object.DestroyImmediate(root);
                source.ClearOverrides();
                ArtViewFactory.ResetOverrides();
            }
        }
    }
}
