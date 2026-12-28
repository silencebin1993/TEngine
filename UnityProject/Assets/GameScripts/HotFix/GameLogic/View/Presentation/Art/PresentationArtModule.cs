using BinGames.Presentation;
using GameLogic.Campaign.Emergence;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// PL-ART-01 表现宿主模块：负责在关开关与切区/读档时递增世代号、同步纯表现层 GroundScarVisuals 与清理缓存。
    /// 无战痕变化时 Tick 仅做整数比较，严格零 GC 分配。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class PresentationArtModule : IPresentationModule
    {
        private int _seenScarRevision = -1;
        private int _seenTexVersion = -1;

        public string Id => PresentationFeatureRegistry.ArtId;

        public void OnEnable()
        {
            _seenScarRevision = -1;
            _seenTexVersion = -1;
            FormalArtRuntimeBridge.Install();
        }

        public void OnDisable()
        {
            _seenScarRevision = -1;
            _seenTexVersion = -1;
            FormalArtRuntimeBridge.Uninstall();
            ArtViewFactory.ClearAll();
            GroundScarVisuals.Clear();
            PresentationArt.ReleaseGroundScarTextures();
            ArtMeshParts.ClearCache();
        }

        public void Rebuild(RebuildReason reason)
        {
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                _seenScarRevision = -1;
                _seenTexVersion = -1;
                FormalArtRuntimeBridge.ClearAllBindings();
                FormalArtRuntimeBridge.ReleaseCachedVatAssets();
                ArtViewFactory.BumpWorldGeneration();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (!frame.InWorld)
            {
                return;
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
