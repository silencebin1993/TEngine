// PL-VFX-03 → production/design/presentation-track/handoff/PL-VFX-03.md
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Combat;
using Unity.Mathematics;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-VFX-03 持续区域与物质反应表现适配器。
    /// 只读内核斑块与 ReactionLog（按 Serial 游标增量消费）；严禁触发慢放/镜头轻推/弹字（避免与主线 ReactionFeedback 重复）。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class MatterVfxPresenter : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.VfxId;

        private MatterVfxJob _job;
        private long _lastReactionSerial;
        private int _reactionsPlayed;

        public int SolidShellCount => _job != null ? _job.SolidShellCount : 0;
        public int ReactionsPlayed => _reactionsPlayed;

        public void OnEnable()
        {
            _job = new MatterVfxJob();
            _lastReactionSerial = 0;
            _reactionsPlayed = 0;
        }

        public void OnDisable()
        {
            _job?.Dispose();
            _job = null;
        }

        public void Rebuild(RebuildReason reason)
        {
            _job?.Dispose();
            _job = new MatterVfxJob();
            _lastReactionSerial = 0;
            _reactionsPlayed = 0;
        }

        public void Tick(in PresentationFrame frame)
        {
            if (_job == null) return;
            IReadOnlyList<ReactionLogEntry> all = ReactionLog.All;
            for (int i = 0; i < all.Count; i++)
            {
                ReactionLogEntry e = all[i];
                if (e != null && e.Serial > _lastReactionSerial)
                {
                    _lastReactionSerial = e.Serial;
                    _reactionsPlayed++;
                }
            }
            if (!PresentationCombatBridge.TryGetObservedCombatView(out ObservedCombatView combat))
            {
                return;
            }
            _job.BeginSync();
            int slots = combat.PatchSlots;
            for (int i = 0; i < slots; i++)
            {
                if (combat.TryGetPatch(i, out CombatZone pz) && pz.Matter > 0)
                {
                    EmgMatter row = combat.MatterRow(pz.Matter);
                    if (row.Solid != 0)
                    {
                        _job.PushSolid(pz.EmgId, pz.Matter,
                            new float3((float)pz.Pos.x, 0f, (float)pz.Pos.y), pz.Radius, pz.Hp, pz.Kinetic);
                    }
                }
            }
            _job.EndSync();
        }
    }
}
