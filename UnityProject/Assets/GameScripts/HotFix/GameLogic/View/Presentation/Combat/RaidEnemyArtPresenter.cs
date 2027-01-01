using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Combat;
using GameLogic.View.Presentation.Art;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View.Presentation.Combat
{
    /// <summary>
    /// 家园/战斗突袭敌军正式 3D 表现托管（纯表现，无 Collider，零模拟改动）：
    /// 为当前观察地点 CombatSite 中尚未绑定 GameObject 视图的存活敌方单位（如 CombatBench.SpawnRaider / 突袭波次）
    /// 创建托管节点于 [PresentationRoot]/RaidEnemyArt，调用 PresentationArt.DressEnemy 装配真 3D 敌军模型并每帧插值同步位置与朝向。
    /// 阵亡、切区、关闭 pl.art/pl.host 时立即 PresentationArt.Undress 并销毁回收节点，零泄漏。
    /// </summary>
    public static class RaidEnemyArtPresenter
    {
        public const string RootName = "RaidEnemyArt";
        private const float UnitHostHeightY = 1.0f;
        private const float MaxTurnRateDegPerSec = 300f;
        private const float NormalSmoothSpeed = 12f;
        private const float MaxSlopeTiltDeg = 20f;

        private sealed class RaidNode
        {
            public int UnitId;
            public GameObject Go;
            public Transform Transform;
            public string ContentId;
            public int Stamp;
            public float LastYawDeg;
            public bool HasYaw;
            public Vector3 SmoothedNormal = Vector3.up;
            public bool HasNormal;
        }

        private static readonly Dictionary<int, RaidNode> Nodes = new Dictionary<int, RaidNode>(32);
        private static readonly List<int> ScratchRemove = new List<int>(32);
        private static GameObject _root;
        private static string _lastSiteId;
        private static bool _lastGenV6Active;
        private static int _stamp;
        private static double _lastCombatTime = double.NaN;

        public static int ActiveCount => Nodes.Count;
        public static Transform Root => _root != null ? _root.transform : null;

        public static int DressedCount
        {
            get
            {
                int count = 0;
                foreach (RaidNode node in Nodes.Values)
                {
                    if (node?.Go != null && PresentationArt.HasActiveVisual(node.Go))
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public static bool TryGetView(int unitId, out Transform view)
        {
            if (unitId > 0 && Nodes.TryGetValue(unitId, out RaidNode node) && node?.Transform != null)
            {
                view = node.Transform;
                return true;
            }
            view = null;
            return false;
        }

        /// <summary>
        /// 按敌方单位类型/行为解析 art_content_map.json 中已核实存在的 enemy contentId。
        /// 优先使用具名敌方记录的 EnemyTypeId，否则按 CombatBehavior 映射。
        /// </summary>
        public static string ResolveEnemyContentId(in ObservedCombatView combat, in CombatUnitView v)
        {
            if (combat.TryGetEnemyContentId(v.Id, out string explicitTypeId) && !string.IsNullOrEmpty(explicitTypeId))
            {
                return explicitTypeId;
            }

            switch (v.Behavior)
            {
                case CombatBehavior.Scout:
                    return "enemy_scout";
                case CombatBehavior.Jammer:
                    return "enemy_jammer";
                case CombatBehavior.Telegraph:
                    return "enemy_strider";
                case CombatBehavior.Repair:
                    return "enemy_repairbot";
                case CombatBehavior.Stalker:
                    return "enemy_echo_hunter";
                case CombatBehavior.Salvo:
                    return "enemy_airburst";
                case CombatBehavior.MineLayer:
                    return "enemy_minelayer";
                case CombatBehavior.Charger:
                    return "enemy_siege_heavy";
                case CombatBehavior.Loader:
                    return "enemy_loader";
                case CombatBehavior.HoldFire:
                    return "enemy_armorbot";
                case CombatBehavior.Raider:
                default:
                    return "enemy_strider";
            }
        }

        public static void Sync(in ObservedCombatView combat, float stepAlpha, bool paused, bool reconcileUnits)
        {
            if (!PresentationArt.IsEnabled)
            {
                if (Nodes.Count > 0 || _root != null)
                {
                    Clear();
                }
                return;
            }

            string siteId = combat.SiteId;
            bool isPlanet = PlanetGroundSampler.IsActiveForSite(siteId);
            bool genV6Changed = isPlanet != _lastGenV6Active;
            if (!string.Equals(_lastSiteId, siteId, StringComparison.Ordinal))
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
            double nowTime = combat.Time;
            float dt = 0f;
            if (!paused)
            {
                if (!double.IsNaN(_lastCombatTime) && nowTime > _lastCombatTime)
                {
                    dt = Mathf.Clamp((float)(nowTime - _lastCombatTime), 0f, 0.1f);
                }
                else
                {
                    dt = Mathf.Clamp(Time.deltaTime, 0f, 0.1f);
                }
            }
            _lastCombatTime = nowTime;
            int slots = combat.SlotCount;

            if (!reconcileUnits)
            {
                if (Nodes.Count == 0 || (paused && !genV6Changed))
                {
                    return;
                }
                for (int i = 0; i < slots; i++)
                {
                    CombatUnitView v = combat.ViewAt(i);
                    if (!v.Alive || !Nodes.TryGetValue(v.Id, out RaidNode node) || node.Transform == null)
                    {
                        continue;
                    }
                    ApplyTransform(node, in v, alpha, isPlanet, dt);
                }
                return;
            }

            _stamp++;
            for (int i = 0; i < slots; i++)
            {
                CombatUnitView v = combat.ViewAt(i);
                if (!v.Alive || v.Kind != CombatUnitKind.Enemy)
                {
                    continue;
                }

                // 已由区域控制器绑定的具名敌人跳过；已在托管表中的突袭敌军正常更新
                if (!Nodes.TryGetValue(v.Id, out RaidNode node))
                {
                    if (combat.TryGetBoundView(v.Id, out _))
                    {
                        continue;
                    }
                    node = CreateNode(in combat, in v);
                    if (node == null)
                    {
                        continue;
                    }
                    Nodes[v.Id] = node;
                    PresentationCombatBridge.RegisterRaidView(v.Id, node.Transform);
                    PresentationArt.DressEnemy(node.Go, node.ContentId);
                }
                else if (node.Go == null || node.Transform == null)
                {
                    PresentationCombatBridge.UnregisterRaidView(v.Id);
                    node = CreateNode(in combat, in v);
                    if (node == null)
                    {
                        Nodes.Remove(v.Id);
                        continue;
                    }
                    Nodes[v.Id] = node;
                    PresentationCombatBridge.RegisterRaidView(v.Id, node.Transform);
                    PresentationArt.DressEnemy(node.Go, node.ContentId);
                }

                node.Stamp = _stamp;
                ApplyTransform(node, in v, alpha, isPlanet, dt);
            }

            ScratchRemove.Clear();
            foreach (KeyValuePair<int, RaidNode> kv in Nodes)
            {
                if (kv.Value == null || kv.Value.Stamp != _stamp || kv.Value.Go == null)
                {
                    ScratchRemove.Add(kv.Key);
                }
            }

            for (int i = 0; i < ScratchRemove.Count; i++)
            {
                int unitId = ScratchRemove[i];
                if (Nodes.TryGetValue(unitId, out RaidNode gone))
                {
                    ReleaseNode(gone);
                }
                Nodes.Remove(unitId);
            }
            ScratchRemove.Clear();
        }

        public static void Clear()
        {
            if (Nodes.Count > 0)
            {
                foreach (RaidNode node in Nodes.Values)
                {
                    ReleaseNode(node);
                }
                Nodes.Clear();
            }

            PresentationCombatBridge.ClearRaidViews();
            _lastSiteId = null;
            _lastGenV6Active = false;
            _lastCombatTime = double.NaN;

            if (_root != null)
            {
                DestroyObject(_root);
                _root = null;
            }
        }

        private static RaidNode CreateNode(in ObservedCombatView combat, in CombatUnitView v)
        {
            string contentId = ResolveEnemyContentId(in combat, in v);
            if (string.IsNullOrEmpty(contentId))
            {
                return null;
            }

            EnsureRoot();
            var go = new GameObject($"RaidEnemy_{v.Id}_{contentId}");
            if (!Application.isPlaying)
            {
                go.hideFlags = HideFlags.DontSave;
            }
            go.transform.SetParent(_root.transform, false);
            return new RaidNode
            {
                UnitId = v.Id,
                Go = go,
                Transform = go.transform,
                ContentId = contentId,
                Stamp = _stamp,
                LastYawDeg = 0f,
            };
        }

        private static void ApplyTransform(RaidNode node, in CombatUnitView v, float alpha, bool isPlanet, float dt)
        {
            double2 pos = math.lerp(v.PrevPosition, v.Position, alpha);
            float gy = 0f;
            Vector3 groundNormal = Vector3.up;
            bool hasSlope = false;
            if (isPlanet && PlanetGroundSampler.SampleHeightAndNormal((float)pos.x, (float)pos.y, out float sampledY, out Vector3 sampledNormal))
            {
                gy = sampledY;
                groundNormal = sampledNormal;
                hasSlope = true;
            }
            node.Transform.position = ViewOrigin.ToView(new Vector3((float)pos.x, gy + UnitHostHeightY, (float)pos.y));

            float dx = v.Facing.x;
            float dz = v.Facing.y;
            if (dx * dx + dz * dz <= 1e-4f)
            {
                dx = (float)(v.Position.x - v.PrevPosition.x);
                dz = (float)(v.Position.y - v.PrevPosition.y);
            }
            if (dx * dx + dz * dz > 1e-4f)
            {
                float targetYawDeg = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
                if (!node.HasYaw || dt <= 1e-5f)
                {
                    node.LastYawDeg = targetYawDeg;
                    node.HasYaw = true;
                }
                else
                {
                    node.LastYawDeg = Mathf.MoveTowardsAngle(node.LastYawDeg, targetYawDeg, MaxTurnRateDegPerSec * dt);
                }
            }

            if (hasSlope)
            {
                if (!node.HasNormal || dt <= 1e-5f)
                {
                    node.SmoothedNormal = groundNormal;
                    node.HasNormal = true;
                }
                else
                {
                    float t = 1f - Mathf.Exp(-dt * NormalSmoothSpeed);
                    node.SmoothedNormal = Vector3.Slerp(node.SmoothedNormal, groundNormal, t).normalized;
                }
                // 严格传入独立逻辑标量 LastYawDeg，绝不回读 transform.eulerAngles.y，彻底杜绝斜坡偏航漂移
                node.Transform.rotation = PlanetGroundSampler.AlignYawToNormal(node.LastYawDeg, node.SmoothedNormal, MaxSlopeTiltDeg);
            }
            else
            {
                node.SmoothedNormal = Vector3.up;
                node.HasNormal = false;
                node.Transform.rotation = Quaternion.Euler(0f, node.LastYawDeg, 0f);
            }
        }

        private static void ReleaseNode(RaidNode node)
        {
            if (node == null)
            {
                return;
            }
            PresentationCombatBridge.UnregisterRaidView(node.UnitId);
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
