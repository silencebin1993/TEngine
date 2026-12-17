using System;
using System.Runtime.CompilerServices;

namespace GameLogic.Campaign
{
    /// <summary>
    /// FG-GAP-272（FG10 FGR-EVT-060 阵营交战 / FGR-EVT-070 遗迹苏醒）：可选世界事件的持久化域。
    /// 全部字段为 <see cref="UnityEngine.JsonUtility"/> 可序列化基础类型与数组，由 <c>CampaignState.WorldEventExtra</c> 挂载随档保存。
    /// 旧档读入时字段为空/默认值，自动补齐为空数组，不影响已有存档兼容。
    /// </summary>
    [Serializable]
    public sealed class WorldEventExtraState
    {
        public int DomainVersion = 1;

        /// <summary>进行中的阵营交战事件实例（按事件导演实例序号 <see cref="FactionClashRecord.Serial"/> 关联）。</summary>
        public FactionClashRecord[] FactionClashes = Array.Empty<FactionClashRecord>();

        /// <summary>进行中的遗迹苏醒事件实例（按事件导演实例序号 <see cref="RelicAwakenRecord.Serial"/> 关联）。</summary>
        public RelicAwakenRecord[] RelicAwakens = Array.Empty<RelicAwakenRecord>();

        /// <summary>统计：本局完成的阵营交战次数（含玩家介入或旁观结案）。</summary>
        public int FactionClashCompleted;

        /// <summary>统计：本局成功供电完成的遗迹苏醒次数。</summary>
        public int RelicAwakenCompleted;
    }

    /// <summary>FG-GAP-272（FGR-EVT-060）：一次进行中的阵营交战实例状态。唯一写入口 <see cref="Env.FactionClashService"/>。</summary>
    [Serializable]
    public sealed class FactionClashRecord
    {
        public int Serial;
        public string FactionA = string.Empty;
        public string FactionB = string.Empty;
        public int KeyA;
        public int KeyB;
        public float X;
        public float Y;
        public int InitialA;
        public int InitialB;
        public int AliveA;
        public int AliveB;
        public int PlayerKillsA;
        public int PlayerKillsB;
        public int ClashAttritionA;
        public int ClashAttritionB;
        public long NextSkirmishTick;
        public int SkirmishStep;
        public bool Spawned;
        public bool PlayerIntervened;
        public string WinnerFaction = string.Empty;
        public string PacketIdA = string.Empty;
        public string PacketIdB = string.Empty;
    }

    /// <summary>FG-GAP-272（FGR-EVT-070）：一次进行中的遗迹苏醒实例状态。唯一写入口 <see cref="Env.RelicAwakenService"/>。</summary>
    [Serializable]
    public sealed class RelicAwakenRecord
    {
        public int Serial;
        public string RelicId = string.Empty;
        public float X;
        public float Y;
        public bool Powered;
        public bool EverPowered;
        public long PoweredTicks;
        public long NextPulseTick;
        public int PulseIndex;
        public int TechAwarded;
    }

    /// <summary>
    /// <see cref="WorldEventExtraState"/> 的统一访问入口：合入 <c>CampaignState.WorldEventExtra</c> 后由 <see cref="StateProvider"/> 直接读写存档字段；
    /// 在共享层尚未挂载前的过渡态退回到按 <see cref="CampaignState"/> 实例隔离的弱引用表，确保编译与自检无缝运行。
    /// </summary>
    public static class WorldEventExtraStateStore
    {
        /// <summary>由 <c>CampaignState</c> 挂载：<c>s =&gt; s == null ? null : (s.WorldEventExtra ??= new WorldEventExtraState())</c>。</summary>
        public static Func<CampaignState, WorldEventExtraState> StateProvider;

        private static readonly ConditionalWeakTable<CampaignState, WorldEventExtraState> Fallback = new ConditionalWeakTable<CampaignState, WorldEventExtraState>();

        public static WorldEventExtraState Get(CampaignState state)
        {
            if (state == null)
            {
                return null;
            }
            WorldEventExtraState st = StateProvider != null
                ? StateProvider(state)
                : Fallback.GetValue(state, _ => new WorldEventExtraState());
            if (st != null)
            {
                st.FactionClashes ??= Array.Empty<FactionClashRecord>();
                st.RelicAwakens ??= Array.Empty<RelicAwakenRecord>();
            }
            return st;
        }
    }
}
