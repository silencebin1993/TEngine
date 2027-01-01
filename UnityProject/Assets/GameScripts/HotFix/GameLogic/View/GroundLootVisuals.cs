using System;
using System.Collections.Generic;
using GameLogic.Campaign;
using GameLogic.Campaign.Economy;
using GameLogic.View.Presentation.Art;
using UnityEngine;

namespace GameLogic.View
{
    /// <summary>
    /// FG8-LOOT-03（FG-GAP-104）：地上的战利品的地面外观（占位几何体，美术阶段整体替换，DEBT-FG8LOOT03-01）——
    /// 地上的三选一数据包（青色扁方块）、地上的黑匣子（深灰方块 + 橙色顶灯）；远征地点里另画地面物（那里 Demo 没有地面物外观）。
    /// 家园星球的地面物（含阵亡 / 丢弃掉落的货）沿用 <c>HomeValleyController</c> 自己的地面物外观，不重复画。
    /// 只在数据包 / 黑匣子 / 地面物版本变了时对账（O(数据包 + 关键物 + 本地点地面物)），按 ID 缓存表现对象，不每帧扫。
    /// </summary>
    public sealed class GroundLootVisuals
    {
        private readonly Dictionary<string, Transform> _views = new Dictionary<string, Transform>(StringComparer.Ordinal);
        private readonly HashSet<string> _live = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _gone = new List<string>();
        private static readonly Dictionary<int, Renderer> BlackBoxBeacons = new Dictionary<int, Renderer>(8);
        private static bool _artHooksInstalled;
        private int _key = int.MinValue;

        private static void EnsureArtHooks()
        {
            if (_artHooksInstalled)
            {
                return;
            }
            _artHooksInstalled = true;
            ArtViewFactory.OnArtDressed += HandleArtDressed;
            ArtViewFactory.OnArtUndressed += HandleArtUndressed;
        }

        private static void HandleArtDressed(GameObject hitbox, string kind, string contentId, ArtInstanceHandle handle)
        {
            if (hitbox == null)
            {
                return;
            }
            if (BlackBoxBeacons.TryGetValue(hitbox.GetInstanceID(), out Renderer beacon) && beacon != null)
            {
                beacon.enabled = false;
            }
        }

        private static void HandleArtUndressed(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return;
            }
            if (BlackBoxBeacons.TryGetValue(hitbox.GetInstanceID(), out Renderer beacon) && beacon != null)
            {
                beacon.enabled = true;
            }
        }

        public int Count => _views.Count;

        public bool Has(string id) => _views.TryGetValue(id, out Transform t) && t != null;

        public static string PacketId(LootPackageRecord p) => "LootPacket_" + p.PacketId;

        public static string BoxId(RegionQuestItemRecord q) => "LootBlackBox_" + q.SalvageInstanceId;

        public static string GroundId(GroundItemRecord g) => "LootGround_" + g.GroundItemId;

        /// <summary>按当前存档对账 <paramref name="regionId"/> 地点的地面战利品外观。<paramref name="includeGround"/> = 也画地面物（远征地点用）。</summary>
        public void Sync(CampaignState s, string regionId, Transform root, bool includeGround)
        {
            if (s == null || root == null)
            {
                return;
            }
            // 关键物数组按引用参与哈希；数组里某条记录的状态被就地改掉（如远征地点里“装载”黑匣子：OnGround → Carried）时引用不变，
            // 所以再带上本地点地上黑匣子的条数（O(关键物条数)，只有几条到几十条），装走 / 掉下都会触发重画。
            int boxesDown = 0;
            foreach (RegionQuestItemRecord q in s.RegionQuestItems ?? Array.Empty<RegionQuestItemRecord>())
            {
                if (q != null && q.State == RegionQuestItemState.OnGround && q.RegionId == regionId)
                {
                    boxesDown++;
                }
            }
            bool isPlanet = string.Equals(regionId, Campaign.Regions.HomeValleyLayout.RegionId, StringComparison.Ordinal);
            bool genV6 = isPlanet && Campaign.WorldSim.WorldPlanetView.GenV6Active;
            int key = HashCode.Combine(LootPickService.Revision, BlackBoxService.Revision ^ (Campaign.Env.HeritageService.Revision * 397), s.RegionQuestItems, s.LootPackets?.Packets, includeGround ? s.GroundItems : null, root, HashCode.Combine(boxesDown, genV6));
            if (key == _key)
            {
                return;
            }
            _key = key;
            _live.Clear();
            foreach (LootPackageRecord p in s.LootPackets?.Packets ?? Array.Empty<LootPackageRecord>())
            {
                if (p == null || p.Holder > 0 || (string.IsNullOrEmpty(p.RegionId) ? Campaign.Regions.HomeValleyLayout.RegionId : p.RegionId) != regionId)
                {
                    continue;
                }
                float gy = isPlanet ? PlanetGroundSampler.SampleY(p.X, p.Y, true) : 0f;
                if (Ensure(PacketId(p), root, new Vector3(p.X, gy + 0.3f, p.Y), PrimitiveType.Cube, new Vector3(0.7f, 0.35f, 0.7f), new Color(0.35f, 0.85f, 0.9f)))
                    PresentationArt.DressItem(_views[PacketId(p)].gameObject, "data_core");
            }
            foreach (RegionQuestItemRecord q in s.RegionQuestItems ?? Array.Empty<RegionQuestItemRecord>())
            {
                if (q == null || q.State != RegionQuestItemState.OnGround || q.RegionId != regionId)
                {
                    continue;
                }
                float gy = isPlanet ? PlanetGroundSampler.SampleY(q.Position.x, q.Position.y, true) : 0f;
                if (Campaign.Env.HeritageService.IsHeritage(q))
                {
                    // FG8-EXP-04（B05 状态可见）：地上的人类遗产（留在遗迹 / 携带者阵亡掉下）占位标记：浅金色方块，美术阶段替换（DEBT-FG8EXP04-02）。
                    if (Ensure("heritage_" + q.SalvageInstanceId, root, new Vector3(q.Position.x, gy + 0.35f, q.Position.y), PrimitiveType.Cube, new Vector3(0.55f, 0.7f, 0.55f), new Color(0.95f, 0.82f, 0.45f)))
                        PresentationArt.DressItem(_views["heritage_" + q.SalvageInstanceId].gameObject, "human_legacy");
                    continue;
                }
                if (!BlackBoxService.IsBlackBox(q))
                {
                    continue;
                }
                string id = BoxId(q);
                if (Ensure(id, root, new Vector3(q.Position.x, gy + 0.3f, q.Position.y), PrimitiveType.Cube, new Vector3(0.6f, 0.6f, 0.6f), new Color(0.18f, 0.18f, 0.2f)))
                {
                    EnsureArtHooks();
                    GameObject beacon = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    beacon.name = id + "_Beacon";
                    beacon.transform.SetParent(_views[id], false);
                    beacon.transform.localPosition = new Vector3(0f, 0.9f, 0f);
                    beacon.transform.localScale = new Vector3(0.5f, 0.5f, 0.5f);
                    Renderer beaconRenderer = beacon.GetComponent<Renderer>();
                    beaconRenderer.sharedMaterial = ViewMaterials.Standard(new Color(1f, 0.55f, 0.15f));
                    UnityObjects.Release(beacon.GetComponent<Collider>());
                    GameObject boxGo = _views[id].gameObject;
                    BlackBoxBeacons[boxGo.GetInstanceID()] = beaconRenderer;
                    PresentationArt.DressItem(boxGo, "black_box");
                    if (PresentationArt.HasActiveVisual(boxGo))
                    {
                        beaconRenderer.enabled = false;
                    }
                }
            }
            if (includeGround)
            {
                foreach (GroundItemRecord g in s.GroundItems ?? Array.Empty<GroundItemRecord>())
                {
                    if (g != null && g.RegionId == regionId && g.Amount > 0)
                    {
                        float gy = isPlanet ? PlanetGroundSampler.SampleY(g.Position.x, g.Position.y, true) : 0f;
                        if (Ensure(GroundId(g), root, new Vector3(g.Position.x, gy + 0.3f, g.Position.y), PrimitiveType.Cube, new Vector3(0.8f, 0.6f, 0.8f), new Color(0.85f, 0.75f, 0.35f)))
                            PresentationArt.DressItem(_views[GroundId(g)].gameObject, g.ResourceType);
                    }
                }
            }
            _gone.Clear();
            foreach (KeyValuePair<string, Transform> kv in _views)
            {
                if (!_live.Contains(kv.Key))
                {
                    _gone.Add(kv.Key);
                }
            }
            foreach (string id in _gone)
            {
                if (_views.TryGetValue(id, out Transform t) && t != null)
                {
                    BlackBoxBeacons.Remove(t.gameObject.GetInstanceID());
                    PresentationArt.Undress(t.gameObject);
                    UnityObjects.Release(t.gameObject);
                }
                _views.Remove(id);
            }
            _gone.Clear();
        }

        /// <summary>有就留着（位置跟着记录走），没有就建一个；返回是不是新建的。</summary>
        private bool Ensure(string id, Transform root, Vector3 at, PrimitiveType shape, Vector3 scale, Color color)
        {
            _live.Add(id);
            if (_views.TryGetValue(id, out Transform t) && t != null)
            {
                t.position = BinGames.Sim.ViewOrigin.ToView(at);
                return false;
            }
            GameObject go = GameObject.CreatePrimitive(shape);
            go.name = id;
            go.transform.SetParent(root, false);
            go.transform.position = BinGames.Sim.ViewOrigin.ToView(at);
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = ViewMaterials.Standard(color);
            UnityObjects.Release(go.GetComponent<Collider>());
            _views[id] = go.transform;
            return true;
        }

        /// <summary>地点卸载时释放全部外观。</summary>
        public void Clear()
        {
            foreach (KeyValuePair<string, Transform> kv in _views)
            {
                if (kv.Value != null)
                {
                    BlackBoxBeacons.Remove(kv.Value.gameObject.GetInstanceID());
                    PresentationArt.Undress(kv.Value.gameObject);
                    UnityObjects.Release(kv.Value.gameObject);
                }
            }
            _views.Clear();
            _key = int.MinValue;
        }
    }
}
