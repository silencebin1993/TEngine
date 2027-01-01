using BinGames.Presentation;
using GameLogic.Campaign;
using GameLogic.Campaign.Emergence;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// PL-ART-01 表现宿主模块：负责在关开关与切区/读档时管理世代号、自动补装中断的存活目标、
    /// 同步纯表现层 GroundScarVisuals 与清理缓存。
    /// 无战痕与待重试变化时 Tick 仅做整数比较，严格零 GC 分配。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class PresentationArtModule : IPresentationModule
    {
        private const float RetryReconcileIntervalSec = 0.25f;

        private int _seenScarRevision = -1;
        private int _seenTexVersion = -1;
        private CampaignState _seenCampaign;
        private bool _hasSeenWorld;
        private float _retryCooldown;

        public string Id => PresentationFeatureRegistry.ArtId;
        public LogisticsArtOverlay LogisticsOverlay { get; } = new LogisticsArtOverlay();

        public void OnEnable()
        {
            _seenScarRevision = -1;
            _seenTexVersion = -1;
            // 延后在首次 Tick/Rebuild 时认领当前战役，避免 StartHomeValley 首帧 OnEnable→Reload 误判成切档而杀死在飞加载。
            _seenCampaign = null;
            _hasSeenWorld = false;
            _retryCooldown = 0f;
            ArtSecondaryJointSystem.IsEnabled = true;
            FormalArtRuntimeBridge.Install();
            LogisticsOverlay.OnEnable();
        }

        public void OnDisable()
        {
            _seenScarRevision = -1;
            _seenTexVersion = -1;
            _seenCampaign = null;
            _hasSeenWorld = false;
            _retryCooldown = 0f;
            LogisticsOverlay.OnDisable();
            ArtSecondaryJointSystem.IsEnabled = false;
            ArtSecondaryJointSystem.Clear();
            FormalArtRuntimeBridge.Uninstall();
            ArtViewFactory.ClearAll();
            GroundScarVisuals.Clear();
            PresentationArt.ReleaseGroundScarTextures();
            ArtMeshParts.ClearCache();
        }

        public void Rebuild(RebuildReason reason)
        {
            LogisticsOverlay.Rebuild(reason);
            if (reason == RebuildReason.SiteSwitch)
            {
                // 切观察地点不会销毁后台已载入地点（如家园）：严禁在此递增全局世代或清空跨地点绑定，
                // 否则会静默截杀新地点 BuildVisuals 刚发起的全部异步 DressAsync！
                _seenScarRevision = -1;
                _seenTexVersion = -1;
                GroundScarVisuals.Clear();
                _retryCooldown = 0f;
                ArtViewFactory.ReconcileUndressed();
                return;
            }

            if (reason == RebuildReason.Reload)
            {
                CampaignState current = CampaignSession.Current;
                bool isFirstEntryToCampaign = !_hasSeenWorld && _seenCampaign == null && current != null;
                _seenScarRevision = -1;
                _seenTexVersion = -1;
                GroundScarVisuals.Clear();

                if (isFirstEntryToCampaign)
                {
                    // 主菜单首次进入当前战役：保留 StartHomeValley/ResumeCampaign 同帧已发起的 DressAsync，绝不自杀中断。
                    _seenCampaign = current;
                    _hasSeenWorld = true;
                    _retryCooldown = 0f;
                    ArtViewFactory.ReconcileUndressed();
                    return;
                }

                // 真正切换战役 / 退出到主菜单 / 外部测试显式请求 Reload：完整清理并递增世代。
                _seenCampaign = current;
                _hasSeenWorld = current != null;
                _retryCooldown = 0f;
                ArtSecondaryJointSystem.Clear();
                FormalArtRuntimeBridge.ClearAllBindings();
                FormalArtRuntimeBridge.ReleaseCachedVatAssets();
                ArtViewFactory.ClearPendingRetries();
                ArtViewFactory.BumpWorldGeneration();
                PresentationArt.ReleaseGroundScarTextures();
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (!frame.InWorld)
            {
                LogisticsOverlay.ResetSkipCells();
                return;
            }

            if (!_hasSeenWorld || (_seenCampaign == null && CampaignSession.Current != null))
            {
                _seenCampaign = CampaignSession.Current;
                _hasSeenWorld = _seenCampaign != null;
            }

            LogisticsOverlay.Tick(in frame);

            if (ArtViewFactory.PendingRetryCount > 0)
            {
                _retryCooldown -= Mathf.Max(0f, frame.RealDt);
                if (_retryCooldown <= 0f)
                {
                    _retryCooldown = RetryReconcileIntervalSec;
                    ArtViewFactory.ReconcileUndressed();
                }
            }

            if (!frame.Paused && frame.GameDt > 0f && ArtSecondaryJointSystem.RegisteredCount > 0)
            {
                ArtSecondaryJointSystem.UpdateFrustum(frame.Camera);
                ArtSecondaryJointSystem.Tick(frame.GameDt);
            }

            int scarRevision = GroundMarkService.Revision;
            int texVersion = PresentationArt.GroundScarTextureVersion;
            if (scarRevision == _seenScarRevision && texVersion == _seenTexVersion)
            {
                return;
            }

            _seenScarRevision = scarRevision;
            _seenTexVersion = texVersion;
            GroundScarVisuals.SyncFromCampaign();
        }
    }
}
