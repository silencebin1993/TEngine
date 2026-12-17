using System;
using System.Collections.Generic;
using BinGames.Sim.Logistics;
using BinGames.Sim.WorldGen;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldGen;
using GameLogic.Core;
using GameLogic.Localization;
using UnityEngine;

namespace GameLogic.Campaign.Env
{
    /// <summary>
    /// FG-GAP-272（FG10 FGR-EVT-070 遗迹苏醒）：家园附近遗迹点临时激活的正向世界事件。
    /// - 触发：事件导演随机安排（停留 1 个游戏日 = <c>GameClock.DaySeconds</c>），选址优先取家园附近已发现的遗迹点（否则取核心附近生成的遗迹点）。
    /// - 供电判定：复用 AOT 电网内核 <see cref="HomeValleyPowerGrid.Kernel"/> 的空间桶查询 <c>CoveringNode</c>（O(1)），
    ///   只要遗迹周边 <see cref="PowerLinkRadius"/> 格内被有稳定供电的子网覆盖，即视为“供电中”。
    /// - 增益与产出：供电持续期间提供明确的研究速度增益（默认 +50%，经 <see cref="ResearchSpeedBonus"/> 接入 <see cref="ResearchService.LabEfficiency"/>），
    ///   并按整数游戏步节拍周期性产出技术数据（走经济账本，事务号幂等防刷）。
    /// - 安全退场与存读档：1 个游戏日结束后自动安全休眠、清除增益并记入事件历史；全部状态存于 <see cref="WorldEventExtraState.RelicAwakens"/> 随档恢复。
    /// </summary>
    public static class RelicAwakenService
    {
        /// <summary>fg.TbWorldEvent 行 ID（遵 FGR-EMG-068 不带 evt 前缀；对应规划文档中的 evt_relic_awaken）。</summary>
        public const string EventId = "relic_awaken";

        public const string BlockNoRelic = "relic_awaken.block.no_relic";

        private const uint SaltPick = 0x52415731u; // "RAW1"

        /// <summary>状态变化版本号（战略地图 / 小地图据此刷新苏醒遗迹标记）。</summary>
        public static int Revision { get; private set; } = 1;

        // ── 会话读数（自检 / 诊断） ──
        public static int StartedCount { get; private set; }
        public static int PowerOnCount { get; private set; }
        public static int PowerOffCount { get; private set; }
        public static int PulsesAwarded { get; private set; }
        public static int CompletedCount { get; private set; }

        /// <summary>自检夹具：覆盖调参值；正式运行恒为 null。</summary>
        public static Func<string, float?> TuningOverrideForTests;

        /// <summary>自检夹具：可覆写供电判定（null = 读真实电网内核）。</summary>
        public static Func<CampaignState, RelicAwakenRecord, bool?> PowerOverrideForTests;

        public sealed class Handler : EventDirectorHandler
        {
            public override string EventId => RelicAwakenService.EventId;

            public override bool CanStart(CampaignState s, EventDirectorDef def, out string reasonKey)
                => RelicAwakenService.CanStart(s, out reasonKey);

            public override bool Prepare(CampaignState s, EventDirectorInstanceRecord r, out string reasonKey)
                => RelicAwakenService.Prepare(s, r, out reasonKey);

            public override void OnStart(CampaignState s, EventDirectorInstanceRecord r)
                => RelicAwakenService.OnStart(s, r);

            public override string FinalOutcome(CampaignState s, EventDirectorInstanceRecord r, string outcome)
                => RelicAwakenService.FinalOutcome(s, r, outcome);

            public override void OnEnd(CampaignState s, EventDirectorInstanceRecord r, string outcome)
                => RelicAwakenService.OnEnd(s, r, outcome);
        }

        public static void ResetSessionState()
        {
            StartedCount = PowerOnCount = PowerOffCount = PulsesAwarded = CompletedCount = 0;
            TuningOverrideForTests = null;
            PowerOverrideForTests = null;
            Revision++;
        }

        private static float T(string id, float fallback) =>
            TuningOverrideForTests?.Invoke(id) is float o ? o : GridContent.TryGetTuning(id, out float v) ? v : fallback;

        /// <summary>家园附近选取苏醒遗迹的最大距离（格）。</summary>
        public static float MaxCoreDistance => Mathf.Max(20f, T("event.relic_awaken.max_distance", 120f));

        /// <summary>供电接入判定半径（格）：电塔或配电中心覆盖范围接触到该半径内即视为接入供电。</summary>
        public static int PowerLinkRadius => Mathf.Clamp(Mathf.RoundToInt(T("event.relic_awaken.power_radius", 2f)), 0, 8);

        /// <summary>供电期间提供的研究速度加成（0.5 = +50%）。</summary>
        public static double ResearchBonus => Math.Max(0.0, T("event.relic_awaken.research_bonus", 0.5f));

        /// <summary>供电期间产出技术数据的周期（游戏秒）。</summary>
        public static float PulseSeconds => Mathf.Max(5f, T("event.relic_awaken.pulse_seconds", 60f));

        /// <summary>每个供电周期产出的技术数据数量。</summary>
        public static int TechPerPulse => Mathf.Max(1, Mathf.RoundToInt(T("event.relic_awaken.tech_per_pulse", 2f)));

        /// <summary>地图上苏醒遗迹的光环半径（格）。</summary>
        public static float MapRingRadius => Mathf.Max(4f, T("event.relic_awaken.ring_radius", 8f));

        private static uint Seed(CampaignState s) => unchecked((uint)(s?.World?.WorldSeed ?? s?.RandomSeed ?? 1));
        private static WorldEventExtraState Extra(CampaignState s) => WorldEventExtraStateStore.Get(s);

        /// <summary>所有进行中的遗迹苏醒实例（只读视图）。</summary>
        public static IReadOnlyList<RelicAwakenRecord> Active(CampaignState s) =>
            Extra(s)?.RelicAwakens ?? Array.Empty<RelicAwakenRecord>();

        public static RelicAwakenRecord Find(CampaignState s, int serial)
        {
            foreach (RelicAwakenRecord rec in Active(s))
            {
                if (rec != null && rec.Serial == serial)
                {
                    return rec;
                }
            }
            return null;
        }

        public static RelicAwakenRecord FindByRelicId(CampaignState s, string relicId)
        {
            if (string.IsNullOrEmpty(relicId))
            {
                return null;
            }
            foreach (RelicAwakenRecord rec in Active(s))
            {
                if (rec != null && rec.RelicId == relicId)
                {
                    return rec;
                }
            }
            return null;
        }

        /// <summary>
        /// 当前因苏醒遗迹供电生效的研究速度加成（0.5 = +50%；无供电中的苏醒遗迹时为 0）。
        /// 接入 <see cref="ResearchService.LabEfficiency"/>，时间结束或断电后立即归零。
        /// </summary>
        public static double ResearchSpeedBonus(CampaignState s)
        {
            foreach (RelicAwakenRecord rec in Active(s))
            {
                if (rec != null && rec.Powered)
                {
                    return ResearchBonus;
                }
            }
            return 0.0;
        }

        /// <summary>是否存在任意供电中的苏醒遗迹。</summary>
        public static bool AnyPowered(CampaignState s) => ResearchSpeedBonus(s) > 0.0;

        // ── 候选遗迹查询 ───────────────────────────────────────────────────────

        private static readonly List<WorldFeature> FeatureScratch = new List<WorldFeature>(32);

        private static List<(string Id, int X, int Y)> CandidateRelics(CampaignState s)
        {
            var candidates = new List<(string Id, int X, int Y)>(8);
            if (s == null || WorldGenService.ContextFor(s) == null)
            {
                return candidates;
            }
            Vector2 core = SignalUplinkService.CorePosition(s);
            float maxD = MaxCoreDistance;
            float maxD2 = maxD * maxD;

            // 1. 优先从已发现的家园遗迹中选取。
            HomeExplorationState exp = HomeExplorationService.StateOf(s);
            if (exp?.RelicsFound != null)
            {
                foreach (string id in exp.RelicsFound)
                {
                    if (!HomeExplorationService.IsRelicId(id) || FindByRelicId(s, id) != null)
                    {
                        continue;
                    }
                    if (HomeExplorationService.TryGetRelic(s, id, out HomeExplorationService.RelicInfo info))
                    {
                        float dx = info.X - core.x;
                        float dy = info.Y - core.y;
                        if (dx * dx + dy * dy <= maxD2)
                        {
                            candidates.Add((id, info.X, info.Y));
                        }
                    }
                }
            }
            if (candidates.Count > 0)
            {
                candidates.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                return candidates;
            }

            // 2. 尚未探索到遗迹时，扫描核心周边可苏醒的生成器遗迹点。
            FeatureScratch.Clear();
            int cx = Mathf.RoundToInt(core.x);
            int cy = Mathf.RoundToInt(core.y);
            int r = Mathf.CeilToInt(maxD);
            WorldGenQuery.FeaturesIn(s, cx - r, cy - r, cx + r, cy + r, FeatureScratch);
            foreach (WorldFeature f in FeatureScratch)
            {
                if (f.Kind != WorldFeatureKind.Relic || FindByRelicId(s, f.Id) != null)
                {
                    continue;
                }
                float dx = f.X - core.x;
                float dy = f.Y - core.y;
                if (dx * dx + dy * dy <= maxD2)
                {
                    candidates.Add((f.Id, f.X, f.Y));
                }
            }
            FeatureScratch.Clear();
            candidates.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            return candidates;
        }

        public static bool CanStart(CampaignState s, out string reasonKey)
        {
            if (CandidateRelics(s).Count == 0)
            {
                reasonKey = BlockNoRelic;
                return false;
            }
            reasonKey = null;
            return true;
        }

        private static bool Prepare(CampaignState s, EventDirectorInstanceRecord r, out string reasonKey)
        {
            WorldEventExtraState extra = Extra(s);
            List<(string Id, int X, int Y)> candidates = CandidateRelics(s);
            if (extra == null || candidates.Count == 0)
            {
                reasonKey = BlockNoRelic;
                return false;
            }
            int idx = (int)(WorldGenMath.Hash(Seed(s), r.Serial, 0, SaltPick) % (uint)candidates.Count);
            (string id, int x, int y) = candidates[idx];
            r.X = x;
            r.Y = y;
            r.RegionId = HomeValleyLayout.RegionId;
            var rec = new RelicAwakenRecord
            {
                Serial = r.Serial,
                RelicId = id,
                X = x,
                Y = y,
                Powered = false,
                EverPowered = false,
                PoweredTicks = 0,
                NextPulseTick = 0,
                PulseIndex = 0,
                TechAwarded = 0,
            };
            var list = new List<RelicAwakenRecord>(extra.RelicAwakens) { rec };
            extra.RelicAwakens = list.ToArray();
            Revision++;
            reasonKey = null;
            return true;
        }

        // ── 供电判定 ───────────────────────────────────────────────────────────

        /// <summary>
        /// 判定该苏醒遗迹此刻是否已接通有效电力：
        /// 复用 <see cref="HomeValleyPowerGrid.Kernel"/> 的空间桶查询（O(1)），检查遗迹周边是否有有电且未欠压瘫痪的子网节点覆盖。
        /// </summary>
        public static bool IsRelicPowered(CampaignState s, RelicAwakenRecord rec)
        {
            if (s == null || rec == null)
            {
                return false;
            }
            if (PowerOverrideForTests != null)
            {
                bool? ov = PowerOverrideForTests(s, rec);
                if (ov.HasValue)
                {
                    return ov.Value;
                }
            }
            PowerKernel k = HomeValleyPowerGrid.Kernel;
            if (k == null || !ReferenceEquals(HomeValleyPowerGrid.BoundState, s))
            {
                HomeValleyPowerGrid.Recompute(s);
                k = HomeValleyPowerGrid.Kernel;
            }
            if (k == null)
            {
                return false;
            }
            int rx = Mathf.RoundToInt(rec.X);
            int ry = Mathf.RoundToInt(rec.Y);
            int pad = PowerLinkRadius;
            int node = k.CoveringNode(rx - pad, ry - pad, rx + pad, ry + pad, out _);
            if (node < 0)
            {
                return false;
            }
            int subnet = k.SubnetOf(node);
            if (subnet < 0 || subnet >= k.SubnetCount)
            {
                return false;
            }
            PowerSubnetInfo info = k.Subnet(subnet);
            // 子网必须具备实际发电或储能放电能力，且没有欠压停机（或无用电负荷但有发电余量）。
            bool hasPower = info.Supply > 0.01f || (info.Stored > 0.01 && info.StorageRate > 0.01f);
            bool healthy = info.Brownouts == 0 || info.Delivered >= info.Demand - 1e-3f;
            return hasPower && healthy;
        }

        // ── 生命周期 ───────────────────────────────────────────────────────────

        private static void OnStart(CampaignState s, EventDirectorInstanceRecord r)
        {
            RelicAwakenRecord rec = Find(s, r.Serial);
            if (rec == null)
            {
                return;
            }
            long pulseTicks = Math.Max(1L, GameClock.TicksFor(PulseSeconds));
            rec.NextPulseTick = GameClock.Ticks + pulseTicks;
            rec.Powered = IsRelicPowered(s, rec);
            if (rec.Powered)
            {
                rec.EverPowered = true;
                PowerOnCount++;
            }
            StartedCount++;
            Revision++;
            HomeExplorationService.Touch();

            double dur = Math.Max(0, (r.EndTick - GameClock.Ticks) / (double)Math.Max(1, GameClock.StepHz));
            int pct = Mathf.RoundToInt((float)(ResearchBonus * 100.0));
            FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, new Vector2(rec.X, rec.Y),
                GameText.Format("relic_awaken.notify.start", Mathf.RoundToInt(rec.X), Mathf.RoundToInt(rec.Y),
                    CalendarService.ShortDuration(dur), pct));
            if (rec.Powered)
            {
                FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, new Vector2(rec.X, rec.Y),
                    GameText.Format("relic_awaken.notify.powered", Mathf.RoundToInt(rec.X), Mathf.RoundToInt(rec.Y), pct));
            }
        }

        /// <summary>由 <see cref="EventDirectorService.WorldStep"/> 每步调用：每秒检查一次供电状态与周期产出（O(进行中苏醒数)）。</summary>
        public static void WorldStep(CampaignState s, long tick)
        {
            WorldEventExtraState extra = Extra(s);
            if (extra == null || extra.RelicAwakens.Length == 0)
            {
                return;
            }
            int stepHz = Math.Max(1, GameClock.StepHz);
            if (tick % stepHz != 0)
            {
                return;
            }
            long pulseTicks = Math.Max(1L, GameClock.TicksFor(PulseSeconds));
            int pct = Mathf.RoundToInt((float)(ResearchBonus * 100.0));

            for (int i = 0; i < extra.RelicAwakens.Length; i++)
            {
                RelicAwakenRecord rec = extra.RelicAwakens[i];
                if (rec == null)
                {
                    continue;
                }
                bool nowPowered = IsRelicPowered(s, rec);
                if (nowPowered != rec.Powered)
                {
                    rec.Powered = nowPowered;
                    Revision++;
                    HomeExplorationService.Touch();
                    if (nowPowered)
                    {
                        rec.EverPowered = true;
                        PowerOnCount++;
                        // 刚接通时对齐下一周期节拍，避免断电期间积压瞬间连发。
                        if (rec.NextPulseTick < tick)
                        {
                            rec.NextPulseTick = tick + pulseTicks;
                        }
                        FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, new Vector2(rec.X, rec.Y),
                            GameText.Format("relic_awaken.notify.powered", Mathf.RoundToInt(rec.X), Mathf.RoundToInt(rec.Y), pct));
                    }
                    else
                    {
                        PowerOffCount++;
                        FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, new Vector2(rec.X, rec.Y),
                            GameText.Format("relic_awaken.notify.unpowered", Mathf.RoundToInt(rec.X), Mathf.RoundToInt(rec.Y)));
                    }
                }
                if (rec.Powered)
                {
                    rec.PoweredTicks += stepHz;
                    if (rec.NextPulseTick <= 0)
                    {
                        rec.NextPulseTick = tick + pulseTicks;
                    }
                    while (tick >= rec.NextPulseTick)
                    {
                        rec.NextPulseTick += pulseTicks;
                        rec.PulseIndex++;
                        int gained = GrantPulseTech(s, rec.Serial, rec.PulseIndex, TechPerPulse);
                        if (gained > 0)
                        {
                            rec.TechAwarded += gained;
                            PulsesAwarded++;
                        }
                    }
                }
            }
        }

        private static int GrantPulseTech(CampaignState s, int serial, int pulseIndex, int amount)
        {
            string tx = "relic-awaken:" + serial.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
                        pulseIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (CampaignEconomyLedger.Find(s, tx) != null)
            {
                return 0;
            }
            CampaignEconomyLedger.ProposeProduce(s, tx, EventId, CampaignEconomyLedger.ResourceTechData, amount);
            CampaignEconomyLedger.Reserve(s, tx);
            CampaignEconomyLedger.MarkRunning(s, tx);
            if (CampaignEconomyLedger.Commit(s, tx).Success)
            {
                HomeInventory.Touch();
                return amount;
            }
            return 0;
        }

        private static string FinalOutcome(CampaignState s, EventDirectorInstanceRecord r, string outcome)
        {
            RelicAwakenRecord rec = Find(s, r.Serial);
            if (rec != null && outcome == EventDirectorService.OutcomeExpired && rec.EverPowered)
            {
                return EventDirectorService.OutcomeSuccess;
            }
            return outcome;
        }

        private static void OnEnd(CampaignState s, EventDirectorInstanceRecord r, string outcome)
        {
            WorldEventExtraState extra = Extra(s);
            RelicAwakenRecord rec = Find(s, r.Serial);
            if (extra == null || rec == null)
            {
                return;
            }
            extra.RelicAwakens = Array.FindAll(extra.RelicAwakens, x => x != null && x.Serial != r.Serial);
            if (rec.EverPowered)
            {
                extra.RelicAwakenCompleted++;
                CompletedCount++;
            }
            EventDirectorService.SetHistoryReward(s, r.Serial, rec.TechAwarded, string.Empty);
            double poweredSec = rec.PoweredTicks / (double)Math.Max(1, GameClock.StepHz);
            FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, new Vector2(rec.X, rec.Y),
                GameText.Format("relic_awaken.notify.ended", Mathf.RoundToInt(rec.X), Mathf.RoundToInt(rec.Y),
                    CalendarService.ShortDuration(poweredSec), rec.TechAwarded));
            Revision++;
            HomeExplorationService.Touch();
        }

        /// <summary>某苏醒遗迹剩余时长（游戏秒）。</summary>
        public static double SecondsLeft(CampaignState s, int serial)
        {
            foreach (EventDirectorInstanceRecord r in EventDirectorService.Active(s))
            {
                if (r != null && r.Serial == serial && r.EventId == EventId)
                {
                    return Math.Max(0.0, (r.EndTick - GameClock.Ticks) / (double)Math.Max(1, GameClock.StepHz));
                }
            }
            return 0.0;
        }

        /// <summary>地图标记文字：标明供电状态、研究加成与剩余时长。</summary>
        public static string MapLabel(CampaignState s, RelicAwakenRecord rec)
        {
            if (rec == null)
            {
                return string.Empty;
            }
            string left = CalendarService.ShortDuration(SecondsLeft(s, rec.Serial));
            if (rec.Powered)
            {
                int pct = Mathf.RoundToInt((float)(ResearchBonus * 100.0));
                return GameText.Format("ui.map.relic_awaken_powered", pct, left);
            }
            return GameText.Format("ui.map.relic_awaken_unpowered", left);
        }
    }
}
