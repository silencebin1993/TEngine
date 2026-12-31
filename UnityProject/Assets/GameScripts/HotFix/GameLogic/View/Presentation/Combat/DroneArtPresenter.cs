using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign.Combat;
using GameLogic.View.Presentation.Art;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View.Presentation.Combat
{
    /// <summary>
    /// 维修无人机与伴飞/蜂群无人机正式 3D 表现托管（纯表现，无 Collider，零模拟改动）：
    /// - 维修无人机：contentId = "repair_drone"，悬停高度 Y = gy + 1.45f + 呼吸微浮；
    /// - 伴飞/蜂群无人机：contentId = "swarm_drone"，悬停高度 Y = gy + 1.35f；
    /// 挂于 [PresentationRoot]/DroneArt，阵亡/过期/切区/关闭 pl.art 时立即 Undress 并销毁回收，零泄漏。
    /// </summary>
    public static class DroneArtPresenter
    {
        public const string RootName = "DroneArt";
        public const string RepairDroneContentId = "repair_drone";
        public const string SwarmDroneContentId = "swarm_drone";
        public const float RepairHoverHeightY = 1.45f;
        public const float SwarmHoverHeightY = 1.35f;
        private const float BreathAmplitude = 0.06f;
        private const float BreathSpeed = 2.4f;

        private sealed class DroneNode
        {
            public int Id;
            public bool IsRepair;
            public GameObject Go;
            public Transform Transform;
            public int Stamp;
            public float LastYawDeg;
        }

        private static readonly Dictionary<int, DroneNode> RepairNodes = new Dictionary<int, DroneNode>(16);
        private static readonly Dictionary<int, DroneNode> SwarmNodes = new Dictionary<int, DroneNode>(32);
        private static readonly List<int> ScratchRemove = new List<int>(32);
        private static GameObject _root;
        private static string _lastSiteId;
        private static bool _lastGenV6Active;
        private static int _stamp;

        public static int RepairDroneCount => RepairNodes.Count;
        public static int SwarmDroneCount => SwarmNodes.Count;
        public static Transform Root => _root != null ? _root.transform : null;

        public static int DressedCount
        {
            get
            {
                int count = 0;
                foreach (DroneNode n in RepairNodes.Values)
                {
                    if (n?.Go != null && PresentationArt.HasActiveVisual(n.Go)) count++;
                }
                foreach (DroneNode n in SwarmNodes.Values)
                {
                    if (n?.Go != null && PresentationArt.HasActiveVisual(n.Go)) count++;
                }
                return count;
            }
        }

        public static bool IsDressedUnit(int unitId)
        {
            return unitId > 0
                   && RepairNodes.TryGetValue(unitId, out DroneNode node)
                   && node?.Go != null
                   && PresentationArt.HasActiveVisual(node.Go);
        }

        public static void Sync(in ObservedCombatView combat, float stepAlpha, bool paused, bool reconcileUnits)
        {
            if (!PresentationArt.IsEnabled)
            {
                if (RepairNodes.Count > 0 || SwarmNodes.Count > 0 || _root != null)
                {
                    Clear();
                }
                return;
            }

            string siteId = combat.SiteId;
            bool isPlanet = PlanetGroundSampler.IsActiveForSite(siteId);
            bool siteChanged = !string.Equals(_lastSiteId, siteId, StringComparison.Ordinal);
            bool genV6Changed = isPlanet != _lastGenV6Active;
            if (siteChanged)
            {
                Clear();
                _lastSiteId = siteId;
                _lastGenV6Active = isPlanet;
                reconcileUnits = true;
            }
            else if (genV6Changed)
            {
                _lastGenV6Active = isPlanet;
            }

            float alpha = Mathf.Clamp01(stepAlpha);
            double time = combat.Time;

            if (!reconcileUnits)
            {
                if (RepairNodes.Count == 0 && SwarmNodes.Count == 0)
                {
                    return;
                }
                if (paused && !genV6Changed)
                {
                    return;
                }

                if (RepairNodes.Count > 0)
                {
                    int slots = combat.SlotCount;
                    for (int i = 0; i < slots; i++)
                    {
                        CombatUnitView v = combat.ViewAt(i);
                        if (!v.Alive || !RepairNodes.TryGetValue(v.Id, out DroneNode node) || node.Transform == null)
                        {
                            continue;
                        }
                        ApplyRepairTransform(node, in v, alpha, isPlanet, time);
                    }
                }

                if (SwarmNodes.Count > 0)
                {
                    int dc = combat.DroneCount;
                    for (int i = 0; i < dc; i++)
                    {
                        if (!combat.TryGetDrone(i, out CombatDrone d) || !SwarmNodes.TryGetValue(d.Id, out DroneNode node) || node.Transform == null)
                        {
                            continue;
                        }
                        ApplySwarmTransform(node, in d, alpha, isPlanet);
                    }
                }
                return;
            }

            _stamp++;

            // 1. 维修无人机（CombatUnitKind.Structure，ExtKey <= -CombatSite.DroneKeyBase，Faction == Player）
            int slotCount = combat.SlotCount;
            for (int i = 0; i < slotCount; i++)
            {
                CombatUnitView v = combat.ViewAt(i);
                if (!v.Alive || !combat.IsRepairDroneUnit(v.Id))
                {
                    continue;
                }

                if (!RepairNodes.TryGetValue(v.Id, out DroneNode node) || node.Go == null || node.Transform == null)
                {
                    if (node != null)
                    {
                        ReleaseNode(node);
                    }
                    node = CreateNode(v.Id, isRepair: true, RepairDroneContentId);
                    if (node == null)
                    {
                        continue;
                    }
                    RepairNodes[v.Id] = node;
                    PresentationCombatBridge.RegisterDroneView(v.Id, node.Transform);
                    // 无人机模型原点已贴底（ground_to_z0=true），使用 TurretHead 布局保持 anchor.localPosition=(0,0,0)，
                    // 避免 UnitCapsule 的 -1m 偏移导致无人机低于修理光束起点（gy + 1.45m）1m。
                    ArtViewFactory.DressAsync(node.Go, "chassis", RepairDroneContentId, ArtAnchorLayout.TurretHead).Forget();
                }

                node.Stamp = _stamp;
                ApplyRepairTransform(node, in v, alpha, isPlanet, time);
            }

            // 2. 伴飞/蜂群无人机（CombatKernel.Drones）
            int droneCount = combat.DroneCount;
            for (int i = 0; i < droneCount; i++)
            {
                if (!combat.TryGetDrone(i, out CombatDrone d) || d.Id <= 0)
                {
                    continue;
                }
                if (!double.IsInfinity(d.Until) && d.Until <= time)
                {
                    continue;
                }

                if (!SwarmNodes.TryGetValue(d.Id, out DroneNode node) || node.Go == null || node.Transform == null)
                {
                    if (node != null)
                    {
                        ReleaseNode(node);
                    }
                    node = CreateNode(d.Id, isRepair: false, SwarmDroneContentId);
                    if (node == null)
                    {
                        continue;
                    }
                    SwarmNodes[d.Id] = node;
                    ArtViewFactory.DressAsync(node.Go, "chassis", SwarmDroneContentId, ArtAnchorLayout.TurretHead).Forget();
                }

                node.Stamp = _stamp;
                ApplySwarmTransform(node, in d, alpha, isPlanet);
            }

            PruneStale(RepairNodes);
            PruneStale(SwarmNodes);

            if (RepairNodes.Count == 0 && SwarmNodes.Count == 0 && _root != null)
            {
                DestroyObject(_root);
                _root = null;
            }
        }

        public static void Clear()
        {
            if (RepairNodes.Count > 0)
            {
                foreach (DroneNode node in RepairNodes.Values)
                {
                    ReleaseNode(node);
                }
                RepairNodes.Clear();
            }

            if (SwarmNodes.Count > 0)
            {
                foreach (DroneNode node in SwarmNodes.Values)
                {
                    ReleaseNode(node);
                }
                SwarmNodes.Clear();
            }

            PresentationCombatBridge.ClearDroneViews();
            _lastSiteId = null;
            _lastGenV6Active = false;

            if (_root != null)
            {
                DestroyObject(_root);
                _root = null;
            }
        }

        private static void PruneStale(Dictionary<int, DroneNode> map)
        {
            if (map.Count == 0)
            {
                return;
            }
            ScratchRemove.Clear();
            foreach (KeyValuePair<int, DroneNode> kv in map)
            {
                if (kv.Value == null || kv.Value.Stamp != _stamp || kv.Value.Go == null)
                {
                    ScratchRemove.Add(kv.Key);
                }
            }
            for (int i = 0; i < ScratchRemove.Count; i++)
            {
                int id = ScratchRemove[i];
                if (map.TryGetValue(id, out DroneNode gone))
                {
                    ReleaseNode(gone);
                }
                map.Remove(id);
            }
            ScratchRemove.Clear();
        }

        private static DroneNode CreateNode(int id, bool isRepair, string contentId)
        {
            EnsureRoot();
            var go = new GameObject($"{(isRepair ? "RepairDrone" : "SwarmDrone")}_{id}_{contentId}");
            if (!Application.isPlaying)
            {
                go.hideFlags = HideFlags.DontSave;
            }
            go.transform.SetParent(_root.transform, false);
            return new DroneNode
            {
                Id = id,
                IsRepair = isRepair,
                Go = go,
                Transform = go.transform,
                Stamp = _stamp,
                LastYawDeg = 0f,
            };
        }

        private static void ApplyRepairTransform(DroneNode node, in CombatUnitView v, float alpha, bool isPlanet, double time)
        {
            double2 pos = math.lerp(v.PrevPosition, v.Position, alpha);
            float gy = isPlanet ? PlanetGroundSampler.SampleY((float)pos.x, (float)pos.y, true) : 0f;
            float breath = Mathf.Sin((float)(time * BreathSpeed + node.Id * 1.1)) * BreathAmplitude;
            node.Transform.position = ViewOrigin.ToView(new Vector3((float)pos.x, gy + RepairHoverHeightY + breath, (float)pos.y));

            float dx = (float)(v.Position.x - v.PrevPosition.x);
            float dz = (float)(v.Position.y - v.PrevPosition.y);
            if (dx * dx + dz * dz <= 1e-4f)
            {
                dx = v.Facing.x;
                dz = v.Facing.y;
            }
            if (dx * dx + dz * dz > 1e-4f)
            {
                node.LastYawDeg = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
            }
            node.Transform.rotation = Quaternion.Euler(0f, node.LastYawDeg, 0f);
        }

        private static void ApplySwarmTransform(DroneNode node, in CombatDrone d, float alpha, bool isPlanet)
        {
            double2 pos = math.lerp(d.Prev, d.Pos, alpha);
            float gy = isPlanet ? PlanetGroundSampler.SampleY((float)pos.x, (float)pos.y, true) : 0f;
            node.Transform.position = ViewOrigin.ToView(new Vector3((float)pos.x, gy + SwarmHoverHeightY, (float)pos.y));

            float dx = (float)(d.Pos.x - d.Prev.x);
            float dz = (float)(d.Pos.y - d.Prev.y);
            if (dx * dx + dz * dz > 1e-4f)
            {
                node.LastYawDeg = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
            }
            node.Transform.rotation = Quaternion.Euler(0f, node.LastYawDeg, 0f);
        }

        private static void ReleaseNode(DroneNode node)
        {
            if (node == null)
            {
                return;
            }
            if (node.IsRepair)
            {
                PresentationCombatBridge.UnregisterDroneView(node.Id);
            }
            if (node.Go != null)
            {
                PresentationArt.Undress(node.Go);
                DestroyObject(node.Go);
                node.Go = null;
                node.Transform = null;
            }
        }

        private static void EnsureRoot()
        {
            if (_root != null)
            {
                return;
            }
            _root = new GameObject(RootName);
            _root.transform.SetParent(PresentationHost.Root, false);
            if (!Application.isPlaying)
            {
                _root.hideFlags = HideFlags.DontSave;
            }
        }

        private static void DestroyObject(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return;
            }
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(obj);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(obj);
            }
        }
    }
}
