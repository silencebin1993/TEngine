// PL-VEH-02 → production/design/presentation-track/handoff/PL-VEH-02.md
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Regions;
using GameLogic.View.Presentation.Art;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-VEH-02 热更适配（O(1) 事件驱动，不每帧跑）：机器表现挂上 / 摘下时在 <see cref="VehicleRigSystem"/> 登记 / 注销两个节点
    /// （优先正式美术节点 <see cref="ArtViewFactory.AnchorName"/>，未挂正式美术时退回 <see cref="PlaceholderSilhouette.PartsName"/>；
    /// 以及形变挂点根 <see cref="MachineMorphView.RigName"/>）；
    /// 装配变更（<see cref="CombatSite.MachineWeaponRefreshed"/>）后 MorphRig 可能被重建，只重取那一台的节点。
    /// 安装：<see cref="Install"/>（PresentationHostBridge 第一次 Tick 时调；自检自己调）。
    /// </summary>
    public static class VehicleRigAdapter
    {
        private static bool _installed;
        private static bool _weaponHooked;
        private static readonly Dictionary<int, int> HitboxToLogicId = new Dictionary<int, int>(32);
        private static readonly Dictionary<int, Transform> LogicIdToBodyRoot = new Dictionary<int, Transform>(32);

        public static void Install()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            PresentationHooks.MachineViewAttached += OnAttached;
            PresentationHooks.MachineViewDetached += OnDetached;
            ArtViewFactory.OnArtDressed += OnArtDressed;
            ArtViewFactory.OnArtUndressed += OnArtUndressed;
        }

        public static bool TryGetLogicId(GameObject hitbox, out int logicId)
        {
            if (hitbox == null)
            {
                logicId = 0;
                return false;
            }
            return HitboxToLogicId.TryGetValue(hitbox.GetInstanceID(), out logicId);
        }

        public static bool TryGetBodyRoot(int logicId, out Transform bodyRoot)
        {
            if (logicId != 0 && LogicIdToBodyRoot.TryGetValue(logicId, out bodyRoot) && bodyRoot != null)
            {
                return true;
            }
            bodyRoot = null;
            return false;
        }

        public static VehicleArchetype ArchetypeOf(string chassisId)
        {
            string a = ChassisCatalog.ResolveArchetype(chassisId);
            return (a == ChassisCatalog.ChassisTrackId || a == ChassisCatalog.ChassisLeggedId) ? VehicleArchetype.Track
                : a == ChassisCatalog.ChassisHoverId ? VehicleArchetype.Hover
                : a == ChassisCatalog.ChassisFixedId ? VehicleArchetype.Fixed
                : VehicleArchetype.Wheel; // 解析不出（null）按轮式
        }

        /// <summary>这台机器表现当前的 MorphRig（RebuildParts 用 Destroy 延迟销毁旧的，同名旧节点本帧还在，所以经挂点组的父节点取新的）。</summary>
        public static Transform MorphRigOf(int logicId, MachineView view)
        {
            Transform g = MachineMorphView.GroupOf(logicId, MorphMask.Limiter);
            if (g != null && g.parent != null && g.parent.parent == view.transform)
            {
                return g.parent;
            }
            return view.transform.Find(MachineMorphView.RigName);
        }

        private static void OnAttached(HomeValleyMachineMarker marker)
        {
            MachineView view = marker?.View;
            if (view == null)
            {
                return;
            }
            if (!_weaponHooked)
            {
                // 第一次挂上时才订阅：MachineMorphView 在同一个 AttachView 里、本接缝之前订阅，事件触发时它先重建 MorphRig、这里后取新节点
                _weaponHooked = true;
                CombatSite.MachineWeaponRefreshed += OnWeaponRefreshed;
            }
            Transform artAnchor = view.transform.Find(ArtViewFactory.AnchorName);
            Transform silhouette = view.transform.Find(PlaceholderSilhouette.PartsName);
            HitboxToLogicId[view.gameObject.GetInstanceID()] = marker.LogicId;
            LogicIdToBodyRoot[marker.LogicId] = view.transform;
            PresentationCombatBridge.RegisterVehicleRig(marker.Site, marker.LogicId, view, marker.UnitId, ArchetypeOf(marker.ChassisId),
                silhouette, MorphRigOf(marker.LogicId, view));
            if (artAnchor != null)
            {
                VehicleRigSystem.ReplaceNode(marker.LogicId, 2, artAnchor);
            }
        }

        private static bool OwnsView(int logicId, MachineView view)
        {
            Transform n0 = VehicleRigSystem.NodeOf(logicId, 0);
            return n0 != null && n0.parent == view.transform;
        }

        private static void OnDetached(int logicId, MachineView view)
        {
            if (view != null)
            {
                HitboxToLogicId.Remove(view.gameObject.GetInstanceID());
            }
            LogicIdToBodyRoot.Remove(logicId);
            VehicleRigSystem.Unregister(logicId, view);
        }

        private static void OnArtDressed(GameObject hitbox, string kind, string contentId, ArtInstanceHandle handle)
        {
            if (hitbox == null || handle == null || !HitboxToLogicId.TryGetValue(hitbox.GetInstanceID(), out int logicId))
            {
                return;
            }
            if (VehicleRigSystem.IsRegistered(logicId))
            {
                VehicleRigSystem.ReplaceNode(logicId, 2, handle.transform);
            }
        }

        private static void OnArtUndressed(GameObject hitbox)
        {
            if (hitbox == null || !HitboxToLogicId.TryGetValue(hitbox.GetInstanceID(), out int logicId))
            {
                return;
            }
            if (VehicleRigSystem.IsRegistered(logicId))
            {
                VehicleRigSystem.ReplaceNode(logicId, 2, null);
            }
        }

        private static void OnWeaponRefreshed(CombatSite site, int logicId)
        {
            if (!VehicleRigSystem.IsRegistered(logicId) || site == null || site.IsDisposed
                || !site.TryGetMachineMarker(logicId, out HomeValleyMachineMarker marker) || marker.View == null
                || !OwnsView(logicId, marker.View)) // 登记的是别处那份表现
            {
                return;
            }
            VehicleRigSystem.ReplaceNode(logicId, 1, MorphRigOf(logicId, marker.View));
        }
    }
}
