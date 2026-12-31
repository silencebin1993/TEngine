// PL-VFX-04 → production/design/presentation-track/handoff/PL-VFX-04.md
using System;
using BinGames.Presentation;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Env;
using GameLogic.View.Presentation.Art;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-VFX-04 残骸持续表现热更适配器（只读内核残骸 + OrbitalDropService.LastWreckId）。
    /// 纯数据差分快照，不生成占位几何体，因此不会与正式 3D 残骸资产冲突；切区/离世界/关闭时立即清空零残留。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class WreckPresenter : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.VfxId;

        private WreckSnapshot _snapshot;
        private int _lastOrbitalWreckId;
        private string _lastSiteId;

        public int ActiveWrecks => _snapshot != null ? _snapshot.ActiveCount : 0;
        public int SmolderingWrecks => _snapshot != null ? _snapshot.SmolderCount : 0;
        public int LastFinishCount => _snapshot != null ? _snapshot.FinishCount : 0;
        public bool UsingFormalArt => PresentationArt.IsEnabled;

        public void OnEnable()
        {
            _snapshot = new WreckSnapshot(42);
            _lastOrbitalWreckId = OrbitalDropService.LastWreckId;
            _lastSiteId = null;
        }

        public void OnDisable()
        {
            _snapshot?.Dispose();
            _snapshot = null;
            _lastSiteId = null;
        }

        public void Rebuild(RebuildReason reason)
        {
            _snapshot?.Clear();
            _lastOrbitalWreckId = OrbitalDropService.LastWreckId;
            _lastSiteId = null;
        }

        public void Tick(in PresentationFrame frame)
        {
            if (_snapshot == null) return;
            if (!frame.InWorld || !PresentationCombatBridge.TryGetObservedCombatView(out ObservedCombatView combat))
            {
                if (_snapshot.ActiveCount > 0 || _lastSiteId != null)
                {
                    _snapshot.Clear();
                    _lastSiteId = null;
                }
                return;
            }
            if (!string.Equals(_lastSiteId, combat.SiteId, StringComparison.Ordinal))
            {
                _snapshot.Clear();
                _lastSiteId = combat.SiteId;
            }
            int orbitalId = OrbitalDropService.LastWreckId;
            _lastOrbitalWreckId = orbitalId;
            _snapshot.BeginFrame();
            int count = combat.WreckCount;
            double now = combat.Time;
            for (int i = 0; i < count; i++)
            {
                if (combat.TryGetWreck(i, out EmgWreck w))
                {
                    _snapshot.PushWreck(
                        w.Id,
                        w.SrcExtKey,
                        new float3((float)w.Pos.x, 0f, (float)w.Pos.y),
                        w.Radius,
                        w.Hp,
                        w.MaxHp,
                        w.Temp,
                        w.Charge,
                        w.Coat,
                        w.Born,
                        w.Until,
                        now,
                        w.Id == orbitalId && orbitalId != 0);
                }
            }
            _snapshot.EndFrame(now);
        }
    }
}
