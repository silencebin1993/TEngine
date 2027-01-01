using System;
using System.Globalization;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.UI.Kit;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using TEngine;
using UnityEngine;

namespace GameLogic.Stage
{
    /// <summary>
    /// 开始游戏、读档与局内切区的真实分阶段异步加载管线：
    /// 1. 点击瞬间第 1 帧立即显示直角玻璃加载屏并推入模态，彻底告别“点击后主线程假死”；
    /// 2. 进入地球归还谷地前先预加载 4 路正式地形/生态/水体/后处理包，杜绝白盒→正式整窗重算与闪方块；
    /// 3. 加载期间暂存并暂停 GameClock（0 模拟步空跑），同时由 WorldView.FrameEnd 持续泵动 Burst 地形流式区块与 ArtViewFactory 真模；
    /// 4. 全部既有同步入口（GameRoot.StartHomeValley / ResumeCampaign 等）原样保留，确保老自检 0 回归。
    /// </summary>
    public static class WorldLoadingPipeline
    {
        public static bool IsLoading { get; private set; }
        public static float DefaultAssetPreloadTimeoutSeconds = 6.0f;
        public static float DefaultTerrainWarmupTimeoutSeconds = 4.0f;
        public static float DefaultModelDressTimeoutSeconds = 5.0f;

        /// <summary>主菜单「新游戏 / 沙盒模式」异步分帧开局。</summary>
        public static async UniTask<bool> StartNewCampaignAsync(
            int slotIndex,
            int seed,
            WorldSettings settings,
            DifficultyChoice difficulty,
            SandboxSetup sandbox,
            bool noStartGuarantee,
            Action closeMenu,
            Action<SaveResult> onSaveFailed)
        {
            if (IsLoading)
            {
                return false;
            }
            IsLoading = true;
            bool pauseHeld = false;
            bool prevPaused = false;
            bool timedOut = false;

            try
            {
                string title = GameText.Get(sandbox != null ? "ui.loading.title.new_sandbox" : "ui.loading.title.new_home");
                SceneLoadingScreenUIToolkit.Show(title, GameText.Get("ui.loading.stage.init"), string.Empty, 0.03f);
                closeMenu?.Invoke();
                await YieldRenderFramesAsync(2);

                // 阶段 2：建档、保存与世界规划
                SceneLoadingScreenUIToolkit.Report(0.08f, GameText.Get("ui.loading.stage.save"), string.Empty);
                string campaignId = Guid.NewGuid().ToString("N");
                CampaignState state = MainMenuUI.BuildNewCampaignState(campaignId, seed, settings, difficulty, sandbox, noStartGuarantee);
                if (Terrain.TerrainV6CampaignBridge.EnableGenV6ForPlayerNewGame && state?.Grid != null)
                {
                    state.Grid.TerrainSourceId = Terrain.TerrainV6GridSource.Id;
                }

                SaveResult saveResult = CampaignSaveService.Save(slotIndex, state, SaveReason.NewCampaign);
                if (!saveResult.Success)
                {
                    Log.Warning($"[WorldLoadingPipeline] 新建战役保存失败（{saveResult.Outcome}）：{saveResult.Message}");
                    SceneLoadingScreenUIToolkit.HideImmediate();
                    onSaveFailed?.Invoke(saveResult);
                    return false;
                }

                SceneLoadingScreenUIToolkit.Report(0.14f, GameText.Get("ui.loading.stage.save"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                MachineRegistry.ResetForNewCampaign();
                CampaignSession.Set(slotIndex, state);
                Campaign.Signal.FirmwareLibrary.OnCampaignEntered(state);
                Campaign.Env.HeritageService.OnCampaignEntered(state);
                Narrative.NarrativeService.OnCampaignEntered(state);
                Act1PacingService.OnCampaignEntered(state);
                Log.Info($"[WorldLoadingPipeline] 新战役已创建：campaignId={campaignId} slot={slotIndex} phase={state.CampaignPhase}");

                SceneLoadingScreenUIToolkit.Report(0.22f, GameText.Get("ui.loading.stage.assets"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                // 阶段 3：预加载地球正式美术/生态/水体/后处理包（彻底避免白盒→正式二次重算）
                await PreloadPlanetAssetsStageAsync(0.22f, 0.42f);

                // 阶段 4：初始化基地与模拟内核（期间暂锁时钟，0 模拟步空跑）
                SceneLoadingScreenUIToolkit.Report(0.45f, GameText.Get("ui.loading.stage.world"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                prevPaused = GameClock.Paused;
                GameClock.SetPaused(true);
                pauseHeld = true;

                GameRoot.StartHomeValley();
                // 保持暂停等待地形区块与首批三维真模就位
                GameClock.SetPaused(true);

                SceneLoadingScreenUIToolkit.Report(0.56f, GameText.Get("ui.loading.stage.terrain"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                // 阶段 5：异步分帧泵动首圈核心地表区块
                timedOut |= await WarmupPlanetTerrainStageAsync(state, 0.56f, 0.78f);

                // 阶段 6：等待首批三维机体与建筑真模就位并校准光照
                timedOut |= await WaitInitialModelsStageAsync(0.78f, 0.94f);
                await FinalizeLightingAndCameraAsync(0.94f, 0.99f);

                GameClock.SetPaused(prevPaused);
                pauseHeld = false;

                string readyDetail = timedOut ? GameText.Get("ui.loading.detail.timeout_continue") : string.Empty;
                await SceneLoadingScreenUIToolkit.FinishAndHideAsync(GameText.Get("ui.loading.stage.ready"), readyDetail);
                return true;
            }
            catch (Exception e)
            {
                Log.Error($"[WorldLoadingPipeline] 新建战役加载异常：{e}");
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                SceneLoadingScreenUIToolkit.HideImmediate();
                throw;
            }
            finally
            {
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                if (SceneLoadingScreenUIToolkit.IsShowing)
                {
                    SceneLoadingScreenUIToolkit.HideImmediate();
                }
                IsLoading = false;
            }
        }

        /// <summary>主菜单「继续游戏 / 读取存档 / 管理副本」异步分帧读档。</summary>
        public static async UniTask<RestoreResult> LoadCampaignFromSlotAsync(
            int slotIndex,
            Action closeMenu,
            Action<RestoreResult> onRestoreFailed)
        {
            if (IsLoading)
            {
                return new RestoreResult(RestoreOutcome.Fail, RestoreStep.VersionAndChecksum, "loading-in-progress", null, false, null);
            }
            IsLoading = true;
            bool pauseHeld = false;
            bool prevPaused = false;
            bool timedOut = false;

            try
            {
                SceneLoadingScreenUIToolkit.Show(
                    GameText.Get("ui.loading.title.resume"),
                    GameText.Get("ui.loading.stage.init"),
                    string.Empty,
                    0.03f);
                await YieldRenderFramesAsync(2);

                // 阶段 2：读取存档与恢复编排
                SceneLoadingScreenUIToolkit.Report(0.08f, GameText.Get("ui.loading.stage.save"), string.Empty);
                RestoreResult result = CampaignRestoreOrchestrator.Restore(slotIndex);
                if (!result.Success)
                {
                    Log.Warning($"[WorldLoadingPipeline] 槽位 {slotIndex} 恢复编排在 {result.FailedStep} 失败：{result.Message}");
                    SceneLoadingScreenUIToolkit.HideImmediate();
                    onRestoreFailed?.Invoke(result);
                    return result;
                }

                if (result.Warnings.Length > 0)
                {
                    Log.Info($"[WorldLoadingPipeline] 槽位 {slotIndex} 恢复编排完成，{result.Warnings.Length} 条提示：" +
                        string.Join(" | ", result.Warnings));
                }

                closeMenu?.Invoke();
                CampaignSession.Set(slotIndex, result.State);
                Campaign.Signal.FirmwareLibrary.OnCampaignEntered(result.State);
                Campaign.Env.HeritageService.OnCampaignEntered(result.State);
                Narrative.NarrativeService.OnCampaignEntered(result.State);
                Act1PacingService.OnCampaignEntered(result.State);
                Log.Info($"[WorldLoadingPipeline] 已读取战役：campaignId={result.State.CampaignId} slot={slotIndex} phase={result.State.CampaignPhase}");

                SceneLoadingScreenUIToolkit.Report(0.22f, GameText.Get("ui.loading.stage.assets"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                // 阶段 3：若目标回到地球表面，先预加载正式美术/生态/水体包
                string resumeRegion = GameRoot.ResolveResumeRegion(result.State);
                if (resumeRegion == HomeValleyLayout.RegionId)
                {
                    await PreloadPlanetAssetsStageAsync(0.22f, 0.42f);
                }
                else
                {
                    SceneLoadingScreenUIToolkit.Report(0.42f, GameText.Get("ui.loading.stage.world"), string.Empty);
                }

                // 阶段 4：载入世界与观察目标地点
                SceneLoadingScreenUIToolkit.Report(0.45f, GameText.Get("ui.loading.stage.world"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                prevPaused = GameClock.Paused;
                GameClock.SetPaused(true);
                pauseHeld = true;

                GameRoot.ResumeCampaign();
                GameClock.SetPaused(true);

                SceneLoadingScreenUIToolkit.Report(0.56f, GameText.Get("ui.loading.stage.terrain"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                // 阶段 5：仅当观察的是地球表面时等待首圈地形区块
                if (WorldView.ObservedSite?.SurfaceKind == WorldSurfaceKind.Planet)
                {
                    timedOut |= await WarmupPlanetTerrainStageAsync(result.State, 0.56f, 0.78f);
                }
                else
                {
                    SceneLoadingScreenUIToolkit.Report(0.78f, GameText.Get("ui.loading.stage.models"), string.Empty);
                }

                // 阶段 6：等待首批三维真模并校准光照
                timedOut |= await WaitInitialModelsStageAsync(0.78f, 0.94f);
                await FinalizeLightingAndCameraAsync(0.94f, 0.99f);

                GameClock.SetPaused(prevPaused);
                pauseHeld = false;

                string readyDetail = timedOut ? GameText.Get("ui.loading.detail.timeout_continue") : string.Empty;
                await SceneLoadingScreenUIToolkit.FinishAndHideAsync(GameText.Get("ui.loading.stage.ready"), readyDetail);
                SaveContentReconciler.RaiseLoadNotices(result.Notices);
                return result;
            }
            catch (Exception e)
            {
                Log.Error($"[WorldLoadingPipeline] 读取存档异常：{e}");
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                SceneLoadingScreenUIToolkit.HideImmediate();
                throw;
            }
            finally
            {
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                if (SceneLoadingScreenUIToolkit.IsShowing)
                {
                    SceneLoadingScreenUIToolkit.HideImmediate();
                }
                IsLoading = false;
            }
        }

        /// <summary>局内重读（失败页重读最近自动档 / 暂停菜单或快捷键快速读档）异步分帧管线。</summary>
        public static async UniTask<RestoreResult> ReloadFromAsync(int slot)
        {
            if (IsLoading)
            {
                return new RestoreResult(RestoreOutcome.Fail, RestoreStep.VersionAndChecksum, "loading-in-progress", null, false, null);
            }
            IsLoading = true;
            bool pauseHeld = false;
            bool prevPaused = false;
            bool timedOut = false;

            try
            {
                SceneLoadingScreenUIToolkit.Show(
                    GameText.Get("ui.loading.title.reload"),
                    GameText.Get("ui.loading.stage.init"),
                    string.Empty,
                    0.04f);
                await YieldRenderFramesAsync(2);

                SceneLoadingScreenUIToolkit.Report(0.10f, GameText.Get("ui.loading.stage.save"), string.Empty);
                UiKitRuntime.CloseWorldUi();
                WorldSimulation.UnloadAll();
                GameRoot.Director?.EndCurrent();
                CampaignSession.Clear();
                GameClock.ResetSession();
                await UniTask.Yield(PlayerLoopTiming.Update);

                RestoreResult result = slot >= 0
                    ? CampaignRestoreOrchestrator.Restore(slot)
                    : new RestoreResult(RestoreOutcome.Fail, RestoreStep.VersionAndChecksum, GameText.Get("save.restore.no_active_slot"), null, false, null);
                if (!result.Success)
                {
                    Log.Warning($"[WorldLoadingPipeline] 局内重读失败：槽位 {slot}，{result.FailedStep}：{result.Message}");
                    SceneLoadingScreenUIToolkit.HideImmediate();
                    GameModule.UI.ShowUIAsync<MainMenuUI>();
                    return result;
                }

                CampaignSession.Set(slot, result.State);
                Campaign.Signal.FirmwareLibrary.OnCampaignEntered(result.State);
                Campaign.Env.HeritageService.OnCampaignEntered(result.State);
                Narrative.NarrativeService.OnCampaignEntered(result.State);
                Act1PacingService.OnCampaignEntered(result.State);

                SceneLoadingScreenUIToolkit.Report(0.24f, GameText.Get("ui.loading.stage.assets"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                if (GameRoot.ResolveResumeRegion(result.State) == HomeValleyLayout.RegionId)
                {
                    await PreloadPlanetAssetsStageAsync(0.24f, 0.44f);
                }

                prevPaused = GameClock.Paused;
                GameClock.SetPaused(true);
                pauseHeld = true;

                SceneLoadingScreenUIToolkit.Report(0.48f, GameText.Get("ui.loading.stage.world"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                GameRoot.ResumeCampaign();
                GameClock.SetPaused(true);

                if (WorldView.ObservedSite?.SurfaceKind == WorldSurfaceKind.Planet)
                {
                    timedOut |= await WarmupPlanetTerrainStageAsync(result.State, 0.56f, 0.78f);
                }
                else
                {
                    SceneLoadingScreenUIToolkit.Report(0.78f, GameText.Get("ui.loading.stage.models"), string.Empty);
                }

                timedOut |= await WaitInitialModelsStageAsync(0.78f, 0.94f);
                await FinalizeLightingAndCameraAsync(0.94f, 0.99f);

                GameClock.SetPaused(prevPaused);
                pauseHeld = false;

                string readyDetail = timedOut ? GameText.Get("ui.loading.detail.timeout_continue") : string.Empty;
                await SceneLoadingScreenUIToolkit.FinishAndHideAsync(GameText.Get("ui.loading.stage.ready"), readyDetail);
                SaveContentReconciler.RaiseLoadNotices(result.Notices);
                return result;
            }
            catch (Exception e)
            {
                Log.Error($"[WorldLoadingPipeline] 局内重读异常：{e}");
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                SceneLoadingScreenUIToolkit.HideImmediate();
                throw;
            }
            finally
            {
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                if (SceneLoadingScreenUIToolkit.IsShowing)
                {
                    SceneLoadingScreenUIToolkit.HideImmediate();
                }
                IsLoading = false;
            }
        }

        /// <summary>局内切区通用异步加载进度条（远征到达、进出室内副本、GM 切区等）。</summary>
        public static async UniTask<bool> TransitionWithActionAsync(string titleText, Func<bool> performSwitch)
        {
            if (performSwitch == null)
            {
                return false;
            }
            if (!Application.isPlaying || IsLoading)
            {
                return performSwitch();
            }

            IsLoading = true;
            bool pauseHeld = false;
            bool prevPaused = GameClock.Paused;
            bool timedOut = false;

            try
            {
                SceneLoadingScreenUIToolkit.Show(
                    titleText,
                    GameText.Get("ui.loading.stage.world"),
                    GameText.Get("ui.loading.detail.switching"),
                    0.08f);
                await YieldRenderFramesAsync(2);

                GameClock.SetPaused(true);
                pauseHeld = true;

                bool ok = performSwitch();
                if (!ok)
                {
                    GameClock.SetPaused(prevPaused);
                    pauseHeld = false;
                    SceneLoadingScreenUIToolkit.HideImmediate();
                    return false;
                }

                // 切换后保持暂停等待表现与真模就绪
                GameClock.SetPaused(true);
                SceneLoadingScreenUIToolkit.Report(0.45f, GameText.Get("ui.loading.stage.terrain"), string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);

                CampaignState state = CampaignSession.Current;
                if (WorldView.ObservedSite?.SurfaceKind == WorldSurfaceKind.Planet && state != null)
                {
                    timedOut |= await WarmupPlanetTerrainStageAsync(state, 0.45f, 0.72f);
                }
                else
                {
                    SceneLoadingScreenUIToolkit.Report(0.72f, GameText.Get("ui.loading.stage.models"), string.Empty);
                }

                timedOut |= await WaitInitialModelsStageAsync(0.72f, 0.94f, timeoutSeconds: 3.5f);
                await FinalizeLightingAndCameraAsync(0.94f, 0.99f);

                GameClock.SetPaused(prevPaused);
                pauseHeld = false;

                string readyDetail = timedOut ? GameText.Get("ui.loading.detail.timeout_continue") : string.Empty;
                await SceneLoadingScreenUIToolkit.FinishAndHideAsync(
                    GameText.Get("ui.loading.stage.ready"),
                    readyDetail,
                    holdAtFullSeconds: 0.08f,
                    fadeSeconds: 0.22f);
                return true;
            }
            catch (Exception e)
            {
                Log.Error($"[WorldLoadingPipeline] 局内切区异常：{e}");
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                SceneLoadingScreenUIToolkit.HideImmediate();
                throw;
            }
            finally
            {
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                if (SceneLoadingScreenUIToolkit.IsShowing)
                {
                    SceneLoadingScreenUIToolkit.HideImmediate();
                }
                IsLoading = false;
            }
        }

        /// <summary>同步切区动作完成后（如撤离返回家园或自动步行进入室内），盖上轻量加载屏等待地表与 3D 真模就绪。</summary>
        public static async UniTask ShowPostSwitchWarmupAsync(string titleText)
        {
            if (!Application.isPlaying || IsLoading)
            {
                return;
            }
            IsLoading = true;
            bool pauseHeld = false;
            bool prevPaused = GameClock.Paused;
            bool timedOut = false;

            try
            {
                SceneLoadingScreenUIToolkit.Show(
                    titleText,
                    GameText.Get("ui.loading.stage.terrain"),
                    GameText.Get("ui.loading.detail.switching"),
                    0.35f);
                GameClock.SetPaused(true);
                pauseHeld = true;
                await UniTask.Yield(PlayerLoopTiming.Update);

                CampaignState state = CampaignSession.Current;
                if (WorldView.ObservedSite?.SurfaceKind == WorldSurfaceKind.Planet && state != null)
                {
                    timedOut |= await WarmupPlanetTerrainStageAsync(state, 0.35f, 0.72f);
                }
                else
                {
                    SceneLoadingScreenUIToolkit.Report(0.72f, GameText.Get("ui.loading.stage.models"), string.Empty);
                }

                timedOut |= await WaitInitialModelsStageAsync(0.72f, 0.94f, timeoutSeconds: 3.5f);
                await FinalizeLightingAndCameraAsync(0.94f, 0.99f);

                GameClock.SetPaused(prevPaused);
                pauseHeld = false;

                string readyDetail = timedOut ? GameText.Get("ui.loading.detail.timeout_continue") : string.Empty;
                await SceneLoadingScreenUIToolkit.FinishAndHideAsync(
                    GameText.Get("ui.loading.stage.ready"),
                    readyDetail,
                    holdAtFullSeconds: 0.08f,
                    fadeSeconds: 0.22f);
            }
            catch (Exception e)
            {
                Log.Error($"[WorldLoadingPipeline] 切区后预热异常：{e}");
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                SceneLoadingScreenUIToolkit.HideImmediate();
                throw;
            }
            finally
            {
                if (pauseHeld)
                {
                    GameClock.SetPaused(prevPaused);
                }
                if (SceneLoadingScreenUIToolkit.IsShowing)
                {
                    SceneLoadingScreenUIToolkit.HideImmediate();
                }
                IsLoading = false;
            }
        }

        public static string TitleForSite(string siteId)
        {
            if (string.IsNullOrEmpty(siteId) || siteId == HomeValleyLayout.RegionId)
            {
                return GameText.Get("ui.loading.title.home");
            }
            if (InteriorSiteService.IsInteriorSurface(siteId))
            {
                return GameText.Format("ui.loading.title.interior", InteriorSiteService.SurfaceName(siteId));
            }
            string siteNameKey = siteId == FoundryOutpostLayout.RegionId
                ? "combat.site.foundry_outpost"
                : "world.site." + siteId + ".name";
            return GameText.Format("ui.loading.title.site", GameText.Get(siteNameKey));
        }

        // ── 阶段子任务 ────────────────────────────────────────────────────────────

        private static async UniTask YieldRenderFramesAsync(int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
        }

        private static async UniTask PreloadPlanetAssetsStageAsync(float from, float to)
        {
            string stage = GameText.Get("ui.loading.stage.assets");
            SceneLoadingScreenUIToolkit.Report(from, stage, GameText.Format("ui.loading.detail.assets", "0", "4"));
            await WorldPlanetView.PreloadPlanetVisualAssetsAsync((done, total) =>
            {
                float ratio = total > 0 ? Mathf.Clamp01(done / (float)total) : 1f;
                string detail = GameText.Format("ui.loading.detail.assets",
                    done.ToString(CultureInfo.InvariantCulture),
                    total.ToString(CultureInfo.InvariantCulture));
                SceneLoadingScreenUIToolkit.Report(Mathf.Lerp(from, to, ratio), stage, detail);
            }, DefaultAssetPreloadTimeoutSeconds);
            SceneLoadingScreenUIToolkit.Report(to, stage, null);
        }

        private static async UniTask<bool> WarmupPlanetTerrainStageAsync(CampaignState state, float from, float to)
        {
            string stage = GameText.Get("ui.loading.stage.terrain");
            float deadline = Time.unscaledTime + DefaultTerrainWarmupTimeoutSeconds;
            while (true)
            {
                bool allReady = WorldPlanetView.GetInitialTerrainWarmupProgress(state, WorldView.PlanetFocusCell, out int ready, out int target);
                float ratio = target > 0 ? Mathf.Clamp01(ready / (float)target) : 1f;
                string detail = target > 0
                    ? GameText.Format("ui.loading.detail.terrain",
                        ready.ToString(CultureInfo.InvariantCulture),
                        target.ToString(CultureInfo.InvariantCulture))
                    : string.Empty;
                SceneLoadingScreenUIToolkit.Report(Mathf.Lerp(from, to, ratio), stage, detail);
                if (allReady)
                {
                    return false;
                }
                if (Time.unscaledTime >= deadline)
                {
                    Log.Info($"[WorldLoadingPipeline] 首圈地表预热达到超时上限（{ready}/{target}），其余区块将在进场后后台流式补齐。");
                    return true;
                }
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
        }

        private static async UniTask<bool> WaitInitialModelsStageAsync(float from, float to, float? timeoutSeconds = null)
        {
            string stage = GameText.Get("ui.loading.stage.models");
            float timeout = timeoutSeconds ?? DefaultModelDressTimeoutSeconds;
            float deadline = Time.unscaledTime + timeout;
            while (true)
            {
                ArtViewFactory.ReconcileUndressed();
                ArtViewFactory.GetDressProgress(out int total, out int active, out int pending, out int fallback);
                int markerPending = WorldPlanetView.PendingMarkerPrefabCount;
                int doneCount = active + fallback;
                int totalWork = total + markerPending;
                float ratio = totalWork > 0 ? Mathf.Clamp01(doneCount / (float)totalWork) : 1f;
                string detail = total > 0
                    ? GameText.Format("ui.loading.detail.models",
                        doneCount.ToString(CultureInfo.InvariantCulture),
                        total.ToString(CultureInfo.InvariantCulture))
                    : string.Empty;
                SceneLoadingScreenUIToolkit.Report(Mathf.Lerp(from, to, ratio), stage, detail);

                if (pending == 0 && ArtViewFactory.PendingRetryCount == 0 && markerPending == 0)
                {
                    return false;
                }
                if (Time.unscaledTime >= deadline)
                {
                    Log.Info($"[WorldLoadingPipeline] 首批三维模型装配达到超时上限（done={doneCount}/{total}, pending={pending}, retry={ArtViewFactory.PendingRetryCount}, markers={markerPending}），继续进入场景。");
                    return true;
                }
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
        }

        private static async UniTask FinalizeLightingAndCameraAsync(float from, float to)
        {
            string stage = GameText.Get("ui.loading.stage.finalize");
            SceneLoadingScreenUIToolkit.Report(from, stage, string.Empty);
            for (int i = 0; i < 2; i++)
            {
                DayNightLighting.Tick(inWorld: true);
                WeatherView.Tick(inWorld: true);
                RoofView.Tick(inWorld: true);
                SceneLoadingScreenUIToolkit.Report(Mathf.Lerp(from, to, (i + 1) * 0.5f), stage, string.Empty);
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
        }
    }
}
