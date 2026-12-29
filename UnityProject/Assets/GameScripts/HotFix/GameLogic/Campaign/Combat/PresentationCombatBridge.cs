// PL-RP-02 / PL-CMB-01 → production/design/presentation-track/handoff/PL-CMB-01.md；SEAMS S-13
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign.WorldSim;
using UnityEngine;

namespace GameLogic.Campaign.Combat
{
    /// <summary>
    /// 表现层只读战斗视图（零 GC 值类型封装，避免 Campaign/Combat/ 以外直接引用 CombatKernel 类型名）。
    /// </summary>
    public readonly struct ObservedCombatView
    {
        private readonly CombatKernel _kernel;

        internal ObservedCombatView(CombatKernel kernel)
        {
            _kernel = kernel;
        }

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
    }

    /// <summary>
    /// 表现泳道经桥接层取战斗内核的唯一入口（FG14 §5 硬约束 3：热更层碰内核只许在 Campaign/Combat/ 内）。
    /// PL 新文件，不改 CombatSite*；表现层拿到只读视图。
    /// </summary>
    public static class PresentationCombatBridge
    {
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
                    combat = new ObservedCombatView(site.Kernel);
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
