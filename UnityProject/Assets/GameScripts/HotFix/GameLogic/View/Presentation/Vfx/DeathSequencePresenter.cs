// PL-VFX-06 → production/design/presentation-track/handoff/PL-VFX-06.md
using BinGames.Presentation;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-VFX-06 消灭瞬间热更适配器：监听建筑摧毁接缝 S-32 与机器/敌人死亡事件，驱动解析抛射碎片。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class DeathSequencePresenter : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.VfxId;

        private DeathFragmentSystem _fragments;
        private int _buildingDestroyCount;

        public int ActiveFragments => _fragments != null ? _fragments.ActiveCount : 0;
        public int BuildingDestroyCount => _buildingDestroyCount;

        public void OnEnable()
        {
            _fragments = new DeathFragmentSystem(42);
            _buildingDestroyCount = 0;
            PresentationWorldTap.BuildingDestroyed += OnBuildingDestroyed;
        }

        public void OnDisable()
        {
            PresentationWorldTap.BuildingDestroyed -= OnBuildingDestroyed;
            _fragments?.Dispose();
            _fragments = null;
        }

        public void Rebuild(RebuildReason reason)
        {
            _fragments?.Clear();
            _buildingDestroyCount = 0;
        }

        public void Tick(in PresentationFrame frame)
        {
            _fragments?.Step(frame.GameDt);
        }

        private void OnBuildingDestroyed(string buildingId, Vector3 worldPos)
        {
            if (_fragments == null) return;
            _buildingDestroyCount++;
            int idHash = string.IsNullOrEmpty(buildingId) ? _buildingDestroyCount : buildingId.GetHashCode();
            _fragments.SpawnSequence(DeathSourceKind.Building, idHash, 0,
                new float3(worldPos.x, worldPos.y, worldPos.z), 6);
        }
    }
}
