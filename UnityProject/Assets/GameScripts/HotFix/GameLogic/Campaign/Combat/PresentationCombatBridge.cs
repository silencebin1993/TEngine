// PL-RP-02 / PL-CMB-01 → production/design/presentation-track/handoff/PL-CMB-01.md；SEAMS S-13
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign.WorldSim;
using UnityEngine;

namespace GameLogic.Campaign.Combat
{
    /// <summary>
    /// 表现泳道经桥接层取战斗内核的唯一入口（FG14 §5 硬约束 3：热更层碰内核只许在 Campaign/Combat/ 内）。
    /// PL 新文件，不改 CombatSite*；表现层拿到内核只读。
    /// </summary>
    public static class PresentationCombatBridge
    {
        public static void RegisterVehicleRig(CombatSite site, int key, object owner, int unitId, VehicleArchetype archetype, Transform a, Transform b)
            => VehicleRigSystem.Register(key, owner, site?.Kernel, unitId, archetype, a, b);

        /// <summary>PL-CMB-01 / PL-VFX-02：读取当前观察地点的非全息战斗内核与渲染器。</summary>
        public static bool TryGetObservedCombat(out CombatKernel kernel, out CombatRenderer renderer)
        {
            string siteId = WorldView.ObservedSiteId;
            if (!string.IsNullOrEmpty(siteId))
            {
                CombatSite site = CombatSites.Get(siteId);
                if (site != null && site.Kernel != null && site.Renderer != null && !site.Renderer.Hologram)
                {
                    kernel = site.Kernel;
                    renderer = site.Renderer;
                    return true;
                }
            }
            kernel = null;
            renderer = null;
            return false;
        }
    }
}
