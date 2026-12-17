using System;
using System.Collections.Generic;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using UnityEngine;

namespace GameLogic.Campaign
{
    /// <summary>
    /// DEBT-FG8OUT01-02：单个地点（家园核心区或某座己方前哨站）的四个时间窗口产量环形桶。
    /// 挂在 <see cref="ProductionStatsState.Sites"/> 随存档保存；旧存档没有该字段或数组为空时自动兼容（不抛异常）。
    /// </summary>
    [Serializable]
    public sealed class SiteProductionStatsRecord
    {
        /// <summary>地点编号："home" = 家园核心区；"op-N" = 己方前哨站（<see cref="OwnOutpostRecord.OutpostId"/>）。</summary>
        public string SiteId = string.Empty;
        /// <summary>四个时间窗口（1 分钟 / 10 分钟 / 1 小时 / 10 小时）的环形桶。</summary>
        public ProdStatTierRecord[] Tiers = Array.Empty<ProdStatTierRecord>();
    }
}

namespace GameLogic.Campaign.Economy
{
    public static partial class ProductionStats
    {
        /// <summary>全局统计（全部地点合计；对应 <see cref="ProductionStatsState.Tiers"/>）。</summary>
        public const string SiteAll = "";

        /// <summary>家园主基地（不属于任何前哨站的归还谷地建筑及默认账户收支）。</summary>
        public const string SiteHome = "home";

        /// <summary>统计面板生产页的一个地点筛选选项。</summary>
        public readonly struct SiteOption
        {
            public readonly string SiteId;
            public readonly string Label;

            public SiteOption(string siteId, string label)
            {
                SiteId = siteId ?? SiteAll;
                Label = label ?? string.Empty;
            }
        }

        // 按 (ProductionStatsState, Sites 数组引用) 缓存 O(1) 地点索引，避免热路径线性扫描。
        private static ProductionStatsState _siteIndexState;
        private static SiteProductionStatsRecord[] _siteIndexRef;
        private static readonly Dictionary<string, SiteProductionStatsRecord> SiteIndex =
            new Dictionary<string, SiteProductionStatsRecord>(StringComparer.Ordinal);

        private static void ResetSiteIndex()
        {
            _siteIndexState = null;
            _siteIndexRef = null;
            SiteIndex.Clear();
        }

        /// <summary>规范化地点 ID：空白一律归为 <see cref="SiteAll"/>（全局）。</summary>
        public static string NormalizeSiteId(string siteId) =>
            string.IsNullOrWhiteSpace(siteId) ? SiteAll : siteId.Trim();

        /// <summary>解析一座建筑归属的统计地点 ID：在前哨站聚合内返回前哨站 ID（"op-N"），否则返回 <see cref="SiteHome"/>。O(1)。</summary>
        public static string ResolveSiteId(CampaignState state, BuildingRecord building) =>
            state == null || building == null ? SiteHome : ResolveSiteId(state, building.Position);

        /// <summary>解析一个世界位置归属的统计地点 ID。O(1)。</summary>
        public static string ResolveSiteId(CampaignState state, Vector2 position)
        {
            if (state == null)
            {
                return SiteHome;
            }
            string outpostId = OwnOutpostService.OutpostIdAt(state, position);
            return string.IsNullOrEmpty(outpostId) ? SiteHome : outpostId;
        }

        /// <summary>地点的玩家显示名（全局 / 家园 / 前哨站名）。</summary>
        public static string SiteDisplayName(CampaignState state, string siteId)
        {
            string norm = NormalizeSiteId(siteId);
            if (norm.Length == 0)
            {
                return GameText.Get("stats.site.all");
            }
            if (norm == SiteHome)
            {
                return GameText.Get("stats.site.home");
            }
            OwnOutpostRecord op = OwnOutpostService.Find(state, norm);
            return op != null ? OwnOutpostService.NameOf(op) : GameText.Format("stats.site.unknown", norm);
        }

        /// <summary>收集统计面板可用的地点筛选列表：全局、家园、以及按编号排序的各已建前哨站。</summary>
        public static void CollectSiteOptions(CampaignState state, List<SiteOption> into)
        {
            into.Clear();
            into.Add(new SiteOption(SiteAll, GameText.Get("stats.site.all")));
            into.Add(new SiteOption(SiteHome, GameText.Get("stats.site.home")));
            IReadOnlyList<OwnOutpostRecord> outposts = OwnOutpostService.All(state);
            if (outposts == null || outposts.Count == 0)
            {
                return;
            }
            var sorted = new List<OwnOutpostRecord>(outposts.Count);
            for (int i = 0; i < outposts.Count; i++)
            {
                OwnOutpostRecord op = outposts[i];
                if (op != null && !string.IsNullOrEmpty(op.OutpostId))
                {
                    sorted.Add(op);
                }
            }
            sorted.Sort((a, b) => a.Serial != b.Serial ? a.Serial.CompareTo(b.Serial) : string.CompareOrdinal(a.OutpostId, b.OutpostId));
            for (int i = 0; i < sorted.Count; i++)
            {
                OwnOutpostRecord op = sorted[i];
                into.Add(new SiteOption(op.OutpostId, OwnOutpostService.NameOf(op)));
            }
        }

        // ── 按地点记账重载 ───────────────────────────────────────────────────────

        /// <summary>按指定地点记账（固体按件、流体按升）；同时累加进全局与该地点。</summary>
        public static void RecordUnits(CampaignState state, ItemDef item, long amount, bool produced, string siteId)
        {
            if (item == null || amount <= 0)
            {
                return;
            }
            Record(state, item.Id, item.Form == ItemForm.Fluid ? amount * 1000L : amount, produced, siteId);
        }

        /// <summary>按建筑所在地点记账（固体按件、流体按升）。</summary>
        public static void RecordUnitsAt(CampaignState state, BuildingRecord building, ItemDef item, long amount, bool produced) =>
            RecordUnits(state, item, amount, produced, ResolveSiteId(state, building));

        /// <summary>按指定地点记账（流体按毫升）；同时累加进全局与该地点。</summary>
        public static void RecordFluidMl(CampaignState state, ItemDef fluid, long ml, bool produced, string siteId)
        {
            if (fluid == null || ml <= 0)
            {
                return;
            }
            Record(state, fluid.Id, ml, produced, siteId);
        }

        /// <summary>按建筑所在地点记账（流体按毫升）。</summary>
        public static void RecordFluidMlAt(CampaignState state, BuildingRecord building, ItemDef fluid, long ml, bool produced) =>
            RecordFluidMl(state, fluid, ml, produced, ResolveSiteId(state, building));

        /// <summary>按指定地点记资源账本收支。</summary>
        public static void RecordResource(CampaignState state, string resourceType, long amount, bool produced, string siteId)
        {
            if (amount > 0 && ItemCatalog.TryGetByResource(resourceType, out ItemDef def))
            {
                RecordUnits(state, def, amount, produced, siteId);
            }
        }

        private static void EnsureSites(ProductionStatsState st)
        {
            if (st.Sites == null)
            {
                st.Sites = Array.Empty<SiteProductionStatsRecord>();
            }
        }

        private static void EnsureSiteIndex(ProductionStatsState st)
        {
            EnsureSites(st);
            if (ReferenceEquals(st, _siteIndexState) && ReferenceEquals(st.Sites, _siteIndexRef))
            {
                return;
            }
            _siteIndexState = st;
            _siteIndexRef = st.Sites;
            SiteIndex.Clear();
            foreach (SiteProductionStatsRecord rec in st.Sites)
            {
                if (rec != null && !string.IsNullOrEmpty(rec.SiteId) && !SiteIndex.ContainsKey(rec.SiteId))
                {
                    SiteIndex[rec.SiteId] = rec;
                }
            }
        }

        private static SiteProductionStatsRecord FindSite(ProductionStatsState st, string siteId)
        {
            if (st == null || string.IsNullOrEmpty(siteId))
            {
                return null;
            }
            EnsureSiteIndex(st);
            return SiteIndex.TryGetValue(siteId, out SiteProductionStatsRecord rec) ? rec : null;
        }

        private static SiteProductionStatsRecord GetOrCreateSite(ProductionStatsState st, string siteId)
        {
            SiteProductionStatsRecord existing = FindSite(st, siteId);
            if (existing != null)
            {
                EnsureTiersArray(existing);
                return existing;
            }
            var rec = new SiteProductionStatsRecord
            {
                SiteId = siteId,
                Tiers = new ProdStatTierRecord[TierCount],
            };
            for (int i = 0; i < TierCount; i++)
            {
                rec.Tiers[i] = new ProdStatTierRecord();
            }
            SiteProductionStatsRecord[] old = st.Sites ?? Array.Empty<SiteProductionStatsRecord>();
            var next = new SiteProductionStatsRecord[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = rec;
            st.Sites = next;
            _siteIndexState = st;
            _siteIndexRef = next;
            SiteIndex[siteId] = rec;
            Revision++;
            return rec;
        }

        private static void EnsureTiersArray(SiteProductionStatsRecord rec)
        {
            if (rec.Tiers != null && rec.Tiers.Length == TierCount)
            {
                return;
            }
            ProdStatTierRecord[] old = rec.Tiers ?? Array.Empty<ProdStatTierRecord>();
            var next = new ProdStatTierRecord[TierCount];
            for (int i = 0; i < TierCount; i++)
            {
                next[i] = i < old.Length && old[i] != null ? old[i] : new ProdStatTierRecord();
            }
            rec.Tiers = next;
        }

        private static void RecordToSite(ProductionStatsState st, string siteId, string itemId, long amount, bool produced, long now, int hz, int n)
        {
            string key = string.IsNullOrWhiteSpace(siteId) ? SiteHome : siteId.Trim();
            SiteProductionStatsRecord rec = GetOrCreateSite(st, key);
            for (int tier = 0; tier < TierCount; tier++)
            {
                ProdStatBucketRecord b = CurrentBucket(rec.Tiers, tier, now, hz, n, _cachedTierSeconds[tier]);
                if (produced)
                {
                    Add(ref b.Produced, itemId, amount);
                }
                else
                {
                    Add(ref b.Consumed, itemId, amount);
                }
            }
        }

        // ── 按地点查询 ───────────────────────────────────────────────────────────

        private static ProdStatTierRecord TierOf(CampaignState state, int tier, string siteId)
        {
            ProductionStatsState st = state?.Stats?.Production;
            if (st == null || tier < 0 || tier >= TierCount)
            {
                return null;
            }
            string norm = NormalizeSiteId(siteId);
            if (norm.Length == 0)
            {
                return TierOfGlobal(st, tier);
            }
            SiteProductionStatsRecord rec = FindSite(st, norm);
            if (rec != null)
            {
                if (rec.Tiers == null || tier >= rec.Tiers.Length)
                {
                    return null;
                }
                ProdStatTierRecord stTier = rec.Tiers[tier];
                return stTier?.Buckets == null || stTier.Buckets.Length == 0 || stTier.BucketSeconds <= 0 ? null : stTier;
            }
            // 旧存档向后兼容：旧档尚未建立任何分地点记录时，查询“家园”默认回退到全局历史桶，不抛异常。
            if (norm == SiteHome && (st.Sites == null || st.Sites.Length == 0))
            {
                return TierOfGlobal(st, tier);
            }
            return null;
        }

        private static ProdStatTierRecord TierOfGlobal(ProductionStatsState st, int tier)
        {
            if (st.Tiers == null || tier < 0 || tier >= st.Tiers.Length)
            {
                return null;
            }
            ProdStatTierRecord t = st.Tiers[tier];
            return t?.Buckets == null || t.Buckets.Length == 0 || t.BucketSeconds <= 0 ? null : t;
        }

        /// <summary>指定地点在某窗口里有收支的全部物品（<paramref name="siteId"/> 为空 = 全局）。O(桶数 × 物品种类)。</summary>
        public static void CollectRates(CampaignState state, int tier, string siteId, List<ItemRate> into)
        {
            into.Clear();
            ProdStatTierRecord t = TierOf(state, tier, siteId);
            if (t == null)
            {
                return;
            }
            long nowIdx = GameClock.Ticks / Math.Max(1L, (long)t.BucketSeconds * Math.Max(1, GameClock.StepHz));
            int n = t.Buckets.Length;
            var raw = new Dictionary<string, (long P, long C)>(StringComparer.Ordinal);
            foreach (ProdStatBucketRecord b in t.Buckets)
            {
                if (b == null || b.Index < 0 || b.Index > nowIdx || b.Index <= nowIdx - n)
                {
                    continue;
                }
                foreach (ItemAmountRecord r in b.Produced ?? Array.Empty<ItemAmountRecord>())
                {
                    if (r != null && r.Amount > 0)
                    {
                        raw.TryGetValue(r.ItemId, out (long P, long C) v);
                        raw[r.ItemId] = (v.P + r.Amount, v.C);
                    }
                }
                foreach (ItemAmountRecord r in b.Consumed ?? Array.Empty<ItemAmountRecord>())
                {
                    if (r != null && r.Amount > 0)
                    {
                        raw.TryGetValue(r.ItemId, out (long P, long C) v);
                        raw[r.ItemId] = (v.P, v.C + r.Amount);
                    }
                }
            }
            float minutes = EffectiveSeconds(state, tier) / 60f;
            foreach (ItemDef d in ItemCatalog.Items)
            {
                if (raw.TryGetValue(d.Id, out (long P, long C) v))
                {
                    into.Add(Make(d, v.P, v.C, minutes));
                }
            }
        }

        /// <summary>一种物品在指定地点与窗口里的收支（没有记录 = 全 0；<paramref name="siteId"/> 为空 = 全局）。</summary>
        public static ItemRate RateOf(CampaignState state, int tier, string siteId, ItemDef item)
        {
            if (item == null)
            {
                return default;
            }
            ProdStatTierRecord t = TierOf(state, tier, siteId);
            long p = 0, c = 0;
            if (t != null)
            {
                long nowIdx = GameClock.Ticks / Math.Max(1L, (long)t.BucketSeconds * Math.Max(1, GameClock.StepHz));
                int n = t.Buckets.Length;
                foreach (ProdStatBucketRecord b in t.Buckets)
                {
                    if (b == null || b.Index < 0 || b.Index > nowIdx || b.Index <= nowIdx - n)
                    {
                        continue;
                    }
                    p += Sum(b.Produced, item.Id);
                    c += Sum(b.Consumed, item.Id);
                }
            }
            return Make(item, p, c, EffectiveSeconds(state, tier) / 60f);
        }

        /// <summary>速率曲线（按指定地点过滤；<paramref name="siteId"/> 为空 = 全局）。</summary>
        public static int Series(CampaignState state, int tier, string siteId, ItemDef item, float[] produced, float[] consumed)
        {
            int n = BucketCount;
            Array.Clear(produced, 0, Math.Min(n, produced.Length));
            Array.Clear(consumed, 0, Math.Min(n, consumed.Length));
            ProdStatTierRecord t = TierOf(state, tier, siteId);
            if (t == null || item == null)
            {
                return Math.Min(n, produced.Length);
            }
            float div = item.Form == ItemForm.Fluid ? 1000f : 1f;
            long nowIdx = GameClock.Ticks / Math.Max(1L, (long)t.BucketSeconds * Math.Max(1, GameClock.StepHz));
            int len = t.Buckets.Length;
            foreach (ProdStatBucketRecord b in t.Buckets)
            {
                if (b == null || b.Index < 0 || b.Index > nowIdx || b.Index <= nowIdx - len)
                {
                    continue;
                }
                int at = len - 1 - (int)(nowIdx - b.Index);
                if (at < 0 || at >= produced.Length || at >= consumed.Length)
                {
                    continue;
                }
                produced[at] = Sum(b.Produced, item.Id) / div;
                consumed[at] = Sum(b.Consumed, item.Id) / div;
            }
            return Math.Min(len, produced.Length);
        }

        /// <summary>指定地点是否有任何生产建筑（<paramref name="siteId"/> 为空 = 全局）。</summary>
        public static bool HasAnyLine(CampaignState state, string siteId)
        {
            if (state == null)
            {
                return false;
            }
            string norm = NormalizeSiteId(siteId);
            if (norm.Length == 0)
            {
                return HasAnyLine(state);
            }
            foreach (BuildingRecord b in state.BuildingRecords ?? Array.Empty<BuildingRecord>())
            {
                if (b != null && b.RegionId == Regions.HomeValleyLayout.RegionId && ProducerCatalog.IsProducer(b.BuildingTypeId)
                    && !Grid.HomeGridService.IsRelocationGhost(b) && ResolveSiteId(state, b) == norm)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>指定地点在任一窗口里是否有过收支记录（<paramref name="siteId"/> 为空 = 全局）。</summary>
        public static bool AnyRecorded(CampaignState state, string siteId = null)
        {
            for (int tier = 0; tier < TierCount; tier++)
            {
                ProdStatTierRecord t = TierOf(state, tier, siteId);
                if (t?.Buckets == null)
                {
                    continue;
                }
                foreach (ProdStatBucketRecord b in t.Buckets)
                {
                    if (b != null && b.Index >= 0 && ((b.Produced?.Length ?? 0) > 0 || (b.Consumed?.Length ?? 0) > 0))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
