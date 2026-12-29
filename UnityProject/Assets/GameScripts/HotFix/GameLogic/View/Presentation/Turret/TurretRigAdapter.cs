// M4 / PL-VEH-05 热更层炮塔表现适配（经 TurretViews / CombatSite 公开门面绑定，严禁直访 CombatSite.Kernel）
using BinGames.Presentation;
using BinGames.Sim.Combat;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.WorldSim;
using GameLogic.Settings;
using UnityEngine;

namespace GameLogic.View.Presentation.Turret
{
    /// <summary>
    /// 炮塔表现轻量适配：同步降低闪光设置、绑定 <see cref="TurretViews"/> 炮塔头节点、
    /// 并经 <see cref="CombatSite"/> 公开门面（严禁直接访问 Kernel）更新朝向与转速。
    /// </summary>
    public static class TurretRigAdapter
    {
        private static bool _installed;
        private static string _seenSiteId;
        private static int _seenSiteRevision = int.MinValue;
        private static int _seenTurretCount = -1;
        private static bool _seenFlashReduced;

        public static void Install()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            ResetSyncCache();
            SyncFromSettings();
        }

        public static void Uninstall()
        {
            if (!_installed)
            {
                return;
            }
            _installed = false;
            ResetSyncCache();
            TurretRigSystem.Clear();
        }

        public static void ResetSyncCache()
        {
            _seenSiteId = null;
            _seenSiteRevision = int.MinValue;
            _seenTurretCount = -1;
        }

        public static void SyncFromSettings()
        {
            bool flash = PresentationAccess.FlashReduction;
            _seenFlashReduced = flash;
            TurretRigSystem.FlashReduced = flash;
        }

        public static bool BindTurretHead(
            int key,
            string buildingId,
            TurretFireArc fireArc = TurretFireArc.Direct,
            int chassisKey = 0,
            VehicleArchetype chassisArchetype = VehicleArchetype.Fixed)
        {
            if (!TurretViews.TryGetHead(buildingId, out Transform head) || head == null)
            {
                return false;
            }
            SyncFromSettings();
            TurretRigSystem.Register(key, head, fireArc, chassisKey, chassisArchetype, head);
            return true;
        }

        public static bool BindTurretFromService(CombatSite site, TurretRecord record, TurretFireArc fireArc = TurretFireArc.Direct)
        {
            if (site == null || site.IsDisposed || record == null)
            {
                return false;
            }
            if (!TurretViews.TryGetHead(record.BuildingId, out Transform head) || head == null)
            {
                return false;
            }
            SyncFromSettings();
            int key = record.Serial;
            TurretRigSystem.Register(key, head, fireArc, 0, VehicleArchetype.Fixed, head);
            UpdateTurretFromSite(site, record, fireArc);
            return true;
        }

        public static void UpdateTurretFromSite(CombatSite site, TurretRecord record, TurretFireArc fireArc = TurretFireArc.Direct, int revision = 0, float cycle = 0f)
        {
            if (site == null || site.IsDisposed || record == null)
            {
                return;
            }
            if (!site.TryGetTurretState(record.Serial, out TurretUnitState st) || !st.Alive)
            {
                return;
            }
            float turnRate = 0f;
            if (site.TryGetTurretWeapon(record.Serial, out CombatWeapon wp))
            {
                turnRate = wp.TurnRate;
            }
            float targetYawDeg = st.Facing.sqrMagnitude > 1e-6f
                ? Mathf.Atan2(st.Facing.x, st.Facing.y) * Mathf.Rad2Deg
                : 0f;
            TurretRigSystem.SetInput(record.Serial, revision, cycle, targetYawDeg, turnRate, fireArc, 0f);
        }

        public static void SyncAllFromSite(CombatSite site, CampaignState state, TurretFireArc defaultArc = TurretFireArc.Direct)
        {
            if (site == null || site.IsDisposed || state == null)
            {
                return;
            }
            if (_seenFlashReduced != PresentationAccess.FlashReduction)
            {
                SyncFromSettings();
            }
            var records = TurretService.All(state);
            int curCount = records.Count;
            int siteRev = int.MinValue;
            if (PresentationCombatBridge.TryGetObservedCombatRevision(out int observedRev)
                && string.Equals(WorldView.ObservedSiteId, site.SiteId, System.StringComparison.Ordinal))
            {
                siteRev = observedRev;
                if (siteRev == _seenSiteRevision
                    && curCount == _seenTurretCount
                    && string.Equals(_seenSiteId, site.SiteId, System.StringComparison.Ordinal))
                {
                    return;
                }
            }

            for (int i = 0; i < curCount; i++)
            {
                TurretRecord r = records[i];
                if (r == null)
                {
                    continue;
                }
                if (!TurretRigSystem.IsRegistered(r.Serial))
                {
                    BindTurretFromService(site, r, defaultArc);
                }
                else
                {
                    UpdateTurretFromSite(site, r, defaultArc, siteRev == int.MinValue ? 0 : siteRev);
                }
            }

            if (siteRev != int.MinValue)
            {
                _seenSiteId = site.SiteId;
                _seenSiteRevision = siteRev;
                _seenTurretCount = curCount;
            }
        }

        /// <summary>正式 3D 炮塔模型挂载完成后重新绑定骨骼节点，使 j_turret_yaw / j_turret_pitch / p_cannon_barrel 立即生效。</summary>
        public static void RebindAllFromSite(CombatSite site, CampaignState state, TurretFireArc defaultArc = TurretFireArc.Direct)
        {
            if (site == null || site.IsDisposed || state == null)
            {
                return;
            }
            ResetSyncCache();
            SyncFromSettings();
            var records = TurretService.All(state);
            for (int i = 0; i < records.Count; i++)
            {
                TurretRecord r = records[i];
                if (r != null)
                {
                    BindTurretFromService(site, r, defaultArc);
                }
            }
        }

        public static void PushTurretObservation(
            int key,
            int revision,
            float cycle,
            float targetYawDeg,
            float turnRateDeg,
            TurretFireArc fireArc = TurretFireArc.Direct,
            float baseYawDeg = 0f)
        {
            SyncFromSettings();
            TurretRigSystem.SetInput(key, revision, cycle, targetYawDeg, turnRateDeg, fireArc, baseYawDeg);
        }

        public static void OnTurretHit(int key)
        {
            TurretRigSystem.TriggerHit(key, PresentationAccess.FlashReduction);
        }

        public static void OnTurretFired(int key)
        {
            TurretRigSystem.TriggerFire(key);
        }

        public static void UnbindTurret(int key)
        {
            ResetSyncCache();
            TurretRigSystem.Unregister(key);
        }

        public static void Clear()
        {
            ResetSyncCache();
            TurretRigSystem.Clear();
        }
    }
}
