// PL-RP-02 / PL-CMB-01 → production/design/presentation-track/handoff/PL-CMB-01.md；SEAMS S-13
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using UnityEngine;

namespace GameLogic.Campaign.Combat
{
    /// <summary>
    /// 表现层只读战斗视图（零 GC 值类型封装，避免 Campaign/Combat/ 以外直接引用 CombatKernel 类型名）。
    /// </summary>
    public readonly struct ObservedCombatView
    {
        private readonly CombatSite _site;
        private readonly CombatKernel _kernel;

        internal ObservedCombatView(CombatSite site)
        {
            _site = site;
            _kernel = site?.Kernel;
        }

        public string SiteId => _site?.SiteId;
        public bool IsHomeValley => _site != null && string.Equals(_site.SiteId, HomeValleyLayout.RegionId, StringComparison.Ordinal);
        public int Revision => _kernel.Revision;
        public double Time => _kernel.Time;
        public int SlotCount => _kernel.SlotCount;
        public CombatUnitView ViewAt(int slot) => _kernel.ViewAt(slot);
        public int ProjectileCount => _kernel.ProjectileCount;
        public bool TryGetProjectile(int index, out CombatProjectile projectile) => _kernel.TryGetProjectile(index, out projectile);
        public int PatchSlots => _kernel.PatchSlots;
        public bool TryGetPatch(int index, out CombatZone patch) => _kernel.TryGetPatch(index, out patch);
        public EmgMatter MatterRow(int code) => _kernel.MatterRow(code);
        public int WreckCount => _kernel.WreckCount;
        public bool TryGetWreck(int index, out EmgWreck wreck) => _kernel.TryGetWreck(index, out wreck);
        public int DroneCount => _kernel.DroneCount;
        public bool TryGetDrone(int index, out CombatDrone drone) => _kernel.TryGetDrone(index, out drone);

        /// <summary>只读判定某内核单位是否为出动中的维修无人机（ExtKey &lt;= -DroneKeyBase 且为己方结构单位）。</summary>
        public bool IsRepairDroneUnit(int unitId)
        {
            if (_kernel == null || unitId <= 0 || !_kernel.TryGetUnit(unitId, out CombatUnitView v))
            {
                return false;
            }
            return v.ExtKey <= -CombatSite.DroneKeyBase
                   && v.Kind == CombatUnitKind.Structure
                   && v.Faction == CombatFaction.Player;
        }

        /// <summary>
        /// 只读查询战斗单位当前是否已绑定表现 Transform（零 GC，不改模拟）：
        /// 依次检查己方机器 Marker、已绑定防御炮塔头、已装配具名敌人与家园突袭敌军托管节点。
        /// </summary>
        public bool TryGetBoundView(int unitId, out Transform view)
        {
            if (unitId > 0)
            {
                if (_site != null)
                {
                    if (_site.TryGetMachineOfUnit(unitId, out int logicId)
                        && _site.TryGetMachineMarker(logicId, out HomeValleyMachineMarker marker)
                        && marker != null
                        && marker.View != null)
                    {
                        view = marker.View.transform;
                        return true;
                    }

                    if (_site.TryGetTurretOfUnit(unitId, out _)
                        && PresentationCombatBridge.TryGetRegisteredTurretView(unitId, out view))
                    {
                        return true;
                    }

                    if (_site.TryGetEnemyOfUnit(unitId, out string enemyInstanceId)
                        && PresentationCombatBridge.TryGetRegisteredEnemyView(enemyInstanceId, out view))
                    {
                        return true;
                    }
                }

                if (PresentationCombatBridge.TryGetRegisteredRaidView(unitId, out view))
                {
                    return true;
                }

                if (PresentationCombatBridge.TryGetRegisteredDroneView(unitId, out view))
                {
                    return true;
                }
            }

            view = null;
            return false;
        }

        /// <summary>只读查询具名敌方单位对应的 enemyTypeId（供正式 3D 装配与映射核查；零 GC）。</summary>
        public bool TryGetEnemyContentId(int unitId, out string enemyTypeId)
        {
            if (unitId > 0 && _site != null && _site.TryGetEnemyOfUnit(unitId, out string enemyInstanceId))
            {
                if (PresentationCombatBridge.TryGetRegisteredEnemyTypeId(enemyInstanceId, out enemyTypeId))
                {
                    return true;
                }

                CampaignState state = CampaignSession.Current;
                var enemies = state?.RegionEnemies;
                if (enemies != null)
                {
                    for (int i = 0; i < enemies.Length; i++)
                    {
                        RegionEnemyRecord rec = enemies[i];
                        if (rec != null && string.Equals(rec.EnemyInstanceId, enemyInstanceId, StringComparison.Ordinal))
                        {
                            enemyTypeId = rec.EnemyTypeId;
                            return !string.IsNullOrEmpty(enemyTypeId);
                        }
                    }
                }
            }

            enemyTypeId = null;
            return false;
        }
    }

    /// <summary>
    /// 表现泳道经桥接层取战斗内核的唯一入口（FG14 §5 硬约束 3：热更层碰内核只许在 Campaign/Combat/ 内）。
    /// PL 新文件，不改 CombatSite*；表现层拿到只读视图。
    /// </summary>
    public static class PresentationCombatBridge
    {
        private static readonly Dictionary<int, Transform> TurretViewsByUnit = new Dictionary<int, Transform>(16);
        private static readonly Dictionary<string, Transform> EnemyViewsByInstanceId = new Dictionary<string, Transform>(32, StringComparer.Ordinal);
        private static readonly Dictionary<string, string> EnemyTypesByInstanceId = new Dictionary<string, string>(32, StringComparer.Ordinal);
        private static readonly Dictionary<int, Transform> RaidViewsByUnit = new Dictionary<int, Transform>(32);
        private static readonly Dictionary<int, Transform> DroneViewsByUnit = new Dictionary<int, Transform>(16);

        public static void RegisterTurretView(int unitId, Transform view)
        {
            if (unitId <= 0 || view == null) return;
            TurretViewsByUnit[unitId] = view;
        }

        public static void UnregisterTurretView(int unitId)
        {
            if (unitId <= 0) return;
            TurretViewsByUnit.Remove(unitId);
        }

        public static void ClearTurretViews() => TurretViewsByUnit.Clear();

        public static bool TryGetRegisteredTurretView(int unitId, out Transform view)
        {
            if (unitId > 0 && TurretViewsByUnit.TryGetValue(unitId, out view) && view != null)
            {
                return true;
            }
            view = null;
            return false;
        }

        public static void RegisterEnemyView(string enemyInstanceId, string enemyTypeId, Transform view)
        {
            if (string.IsNullOrEmpty(enemyInstanceId) || view == null) return;
            EnemyViewsByInstanceId[enemyInstanceId] = view;
            if (!string.IsNullOrEmpty(enemyTypeId))
            {
                EnemyTypesByInstanceId[enemyInstanceId] = enemyTypeId;
            }
        }

        public static void UnregisterEnemyView(string enemyInstanceId)
        {
            if (string.IsNullOrEmpty(enemyInstanceId)) return;
            EnemyViewsByInstanceId.Remove(enemyInstanceId);
            EnemyTypesByInstanceId.Remove(enemyInstanceId);
        }

        public static void ClearEnemyViews()
        {
            EnemyViewsByInstanceId.Clear();
            EnemyTypesByInstanceId.Clear();
        }

        public static bool TryGetRegisteredEnemyView(string enemyInstanceId, out Transform view)
        {
            if (!string.IsNullOrEmpty(enemyInstanceId) && EnemyViewsByInstanceId.TryGetValue(enemyInstanceId, out view) && view != null)
            {
                return true;
            }
            view = null;
            return false;
        }

        public static bool TryGetRegisteredEnemyTypeId(string enemyInstanceId, out string enemyTypeId)
        {
            if (!string.IsNullOrEmpty(enemyInstanceId) && EnemyTypesByInstanceId.TryGetValue(enemyInstanceId, out enemyTypeId) && !string.IsNullOrEmpty(enemyTypeId))
            {
                return true;
            }
            enemyTypeId = null;
            return false;
        }

        public static void RegisterRaidView(int unitId, Transform view)
        {
            if (unitId <= 0 || view == null) return;
            RaidViewsByUnit[unitId] = view;
        }

        public static void UnregisterRaidView(int unitId)
        {
            if (unitId <= 0) return;
            RaidViewsByUnit.Remove(unitId);
        }

        public static void ClearRaidViews() => RaidViewsByUnit.Clear();

        public static bool TryGetRegisteredRaidView(int unitId, out Transform view)
        {
            if (unitId > 0 && RaidViewsByUnit.TryGetValue(unitId, out view) && view != null)
            {
                return true;
            }
            view = null;
            return false;
        }

        public static void RegisterDroneView(int unitId, Transform view)
        {
            if (unitId <= 0 || view == null) return;
            DroneViewsByUnit[unitId] = view;
        }

        public static void UnregisterDroneView(int unitId)
        {
            if (unitId <= 0) return;
            DroneViewsByUnit.Remove(unitId);
        }

        public static void ClearDroneViews() => DroneViewsByUnit.Clear();

        public static bool TryGetRegisteredDroneView(int unitId, out Transform view)
        {
            if (unitId > 0 && DroneViewsByUnit.TryGetValue(unitId, out view) && view != null)
            {
                return true;
            }
            view = null;
            return false;
        }

        public static void RegisterVehicleRig(CombatSite site, int key, object owner, int unitId, VehicleArchetype archetype, Transform a, Transform b)
            => VehicleRigSystem.Register(key, owner, site?.Kernel, unitId, archetype, a, b);

        /// <summary>PL-CMB-01 / PL-VFX-02/03/04：读取当前观察地点非全息战斗的只读视图。</summary>
        public static bool TryGetObservedCombatView(out ObservedCombatView combat)
        {
            string siteId = WorldView.ObservedSiteId;
            if (!string.IsNullOrEmpty(siteId))
            {
                CombatSite site = CombatSites.Get(siteId);
                if (site != null && site.Kernel != null && !site.Kernel.IsDisposed && site.Renderer != null && !site.Renderer.Hologram)
                {
                    combat = new ObservedCombatView(site);
                    return true;
                }
            }
            combat = default;
            return false;
        }

        /// <summary>PL-VEH-05：仅返回当前观察地点非全息战斗内核的 Revision，避免表现层热更代码直接引用 CombatKernel 类型。</summary>
        public static bool TryGetObservedCombatRevision(out int revision)
        {
            string siteId = WorldView.ObservedSiteId;
            if (!string.IsNullOrEmpty(siteId))
            {
                CombatSite site = CombatSites.Get(siteId);
                if (site != null && site.Kernel != null && !site.Kernel.IsDisposed && site.Renderer != null && !site.Renderer.Hologram)
                {
                    revision = site.Kernel.Revision;
                    return true;
                }
            }
            revision = int.MinValue;
            return false;
        }
    }
}
