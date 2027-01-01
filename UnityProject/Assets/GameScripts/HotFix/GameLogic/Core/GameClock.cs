using System;
using System.Globalization;
using GameLogic.Campaign;
using GameLogic.Campaign.Grid;
using GameLogic.Localization;
using TEngine;

namespace GameLogic.Core
{
    /// <summary>
    /// FG0-ARCH-01（FG14 FGR-ARC-009 统一游戏时钟、FGR-ARC-010 固定步长；FG07 FGR-ENV-001 时间单位）：整个世界唯一的游戏时钟。
    ///
    /// - **唯一的暂停与倍速**：暂停、0.5x / 1x / 2x / 3x 只在这里；家园、远征地点、行进中的突袭、生产、研究、解析……所有计时系统都由
    ///   <see cref="Campaign.WorldSim.WorldSimulation"/> 按本时钟给出的固定步驱动，暂停时同时停、倍速时同比例加速。
    /// - **固定步长**：每步 1 / clock.sim_step_hz 游戏秒。倍速只改变每一帧跑几步，不改变每步的 dt，所以同一段游戏时间在 0.5x～3x 下
    ///   执行的是完全相同的步序列，结果与 1x 逐字段一致（FGR-ARC-009“结果与 1x 一致”）。
    /// - **接入锁 1x**：接入（直控）一台机器时整个世界固定 1x（Demo 的 directLocked 语义推广到全世界：世界只有一个时钟，不能一边 3x 一边 1x）。
    /// - **游戏日**：第 N 日 HH:MM 由 <see cref="GameSeconds"/> 与 clock.day_seconds / clock.start_hour 推导（1x 下 1 游戏日 = 20 分钟）。
    /// - 旧入口 <see cref="StrategyClock"/> 保留为本类的外观（旧细胞阶段与既有自检仍按它读写倍率）。
    ///
    /// 每帧开销 O(1)（与实体数无关）；状态随存档往返（<see cref="GameClockState"/>：步数、步长频率、游戏秒、第几日）。
    /// </summary>
    public static class GameClock
    {
        /// <summary>FGR-ENV-001 / FGR-ARC-009 规定的倍速档（与输入动作 SpeedHalf / SpeedNormal / SpeedDouble / SpeedTriple 一一对应，
        /// 属于规格结构而不是调参数值，所以写在代码里；每档的键位在 fg.TbInputAction）。</summary>
        public static readonly float[] Speeds = { 0.5f, 1f, 2f, 3f };

        public static float Speed { get; private set; } = 1f;
        public static bool Paused { get; private set; }
        /// <summary>当前是否处于接入（直控）视角——整个世界锁 1x。由全局镜头每帧写入。</summary>
        public static bool DirectLocked { get; private set; }
        /// <summary>本帧实际生效的倍率（接入时恒为 1）。</summary>
        public static float EffectiveSpeed => DirectLocked ? 1f : Speed;

        /// <summary>已执行的固定模拟步数（确定性时间轴）。</summary>
        public static long Ticks { get; private set; }
        public static int StepHz { get; private set; } = 60;
        public static float StepSeconds => 1f / StepHz;
        /// <summary>已模拟的游戏秒数（1x 下等于真实秒数）。</summary>
        public static double GameSeconds => Ticks / (double)StepHz;

        /// <summary>
        /// FG1-E2E-01（DEBT-FG1SIG07-05）：一段游戏秒换成统一时钟步数（四舍五入到整步）。进存档的“到哪一刻 / 累计多久”一律存整数步：
        /// 游戏秒是 1/StepHz 的倍数，存成浮点经 JsonUtility 读回偶尔差 1 ulp，存读档往返逐字段对照就会不一致。
        /// </summary>
        public static long TicksFor(double seconds) => (long)Math.Round(seconds * StepHz);

        /// <summary>从现在起再过 <paramref name="seconds"/> 游戏秒是第几步（存档里“到期步”的写法）。</summary>
        public static long TickAfter(double seconds) => Ticks + TicksFor(seconds);

        /// <summary>到期步 <paramref name="readyTick"/> 还剩多少游戏秒（0 = 已到期；readyTick ≤ 0 视为没有计时）。</summary>
        public static double SecondsUntil(long readyTick) => readyTick <= 0 ? 0 : Math.Max(0, (readyTick - Ticks) / (double)StepHz);

        /// <summary>本帧按倍率缩放后的游戏时间（暂停为 0）。只给"玩家本帧的实时输入"（接入移动、交互进度）用；
        /// 一切会被观察影响的模拟都必须走固定步（<see cref="Campaign.WorldSim.WorldSimulation"/>）。</summary>
        public static float FrameScaledDt { get; private set; }

        /// <summary>FG0-ARCH-03：距上一个模拟步已经过去的比例（0～1，= 累计量 / 步长）。表现层用它在上一步与本步位置之间插值
        /// （60 Hz 模拟在任意帧率、任意倍速下画面连续）；只影响画面，不影响模拟。</summary>
        public static float StepAlpha => (float)Math.Min(1.0, Math.Max(0.0, _accumulator * StepHz));
        public static int LastFrameSteps { get; private set; }

        /// <summary>
        /// FG3-LOG-09（DEBT-FG0ARCH01-09）：本帧实际模拟的游戏时间（= 本帧执行的模拟步数 × 步长；暂停为 0，步内触发暂停后按实际执行的步数）。
        /// 接入 / 交互的计时（交互读条、失联宽限）按它推进而不是按帧时间：同一输入在同一批模拟步里按住，结果与帧率无关（按步量化，1 步 = 1/StepHz 游戏秒）。
        /// </summary>
        public static float FrameStepSeconds => LastFrameSteps / (float)StepHz;
        /// <summary>因单帧步数上限而丢弃的步数累计（世界短暂变慢，不跳步；性能证据用）。</summary>
        public static long DroppedSteps { get; private set; }
        /// <summary>暂停 / 倍速变化计数（HUD 与自检用）。</summary>
        public static int Revision { get; private set; }

        private static double _accumulator;
        private static int _maxStepsPerFrame = 12;
        private static float _maxFrameSeconds = 0.25f;
        private static double _daySeconds = 1200.0;
        private static double _startHour = 6.0;

        // ── 暂停与倍速 ──────────────────────────────────────────────────────────

        public static void SetSpeed(float multiplier)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
            if (multiplier > Speeds[Speeds.Length - 1])
            {
                float gmSpeed = Math.Min(10f, Math.Max(Speeds[Speeds.Length - 1], multiplier));
                if (!gmSpeed.Equals(Speed))
                {
                    Speed = gmSpeed;
                    Revision++;
                }
                return;
            }
#endif
            float nearest = Speeds[0];
            float best = Math.Abs(multiplier - nearest);
            foreach (float s in Speeds)
            {
                float d = Math.Abs(multiplier - s);
                if (d < best)
                {
                    nearest = s;
                    best = d;
                }
            }
            if (!nearest.Equals(Speed))
            {
                Speed = nearest;
                Revision++;
            }
        }

        public static void CycleSpeed()
        {
            int index = Array.IndexOf(Speeds, Speed);
            SetSpeed(Speeds[(index < 0 ? 0 : index + 1) % Speeds.Length]);
        }

        public static void SetPaused(bool paused)
        {
            if (Paused != paused)
            {
                Paused = paused;
                Revision++;
            }
        }

        public static void TogglePause() => SetPaused(!Paused);

        // ── FG2-FW-04 反应首次触发的慢放（FGR-FW-043）──────────────────────────
        // 慢放只改变“每一帧跑几步”（真实时间里的节奏），不改变每步的 dt：模拟结果与不慢放逐字段一致（观察与否一致）。
        // 慢放时长按真实秒计、只在世界不暂停时流逝（暂停时冻结，继续后接着慢完）；倍率乘在当前倍速上（0.5x～3x 都成比例变慢）。

        private static float _slowLeft;
        private static float _slowFactor = 1f;

        /// <summary>此刻的慢放倍率（没有慢放 = 1）。</summary>
        public static float SlowMotionFactor => _slowLeft > 0f ? _slowFactor : 1f;

        /// <summary>慢放还剩多少真实秒（暂停时不减）。</summary>
        public static float SlowMotionSecondsLeft => _slowLeft;

        /// <summary>本进程累计开始慢放的次数（自检断言“只发生一次”）。</summary>
        public static int SlowMotionStarts { get; private set; }

        /// <summary>开始一段慢放：<paramref name="realSeconds"/> 真实秒内世界按 <paramref name="factor"/>（0～1）倍的节奏推进。已在慢放时取较长的剩余与较慢的倍率。</summary>
        public static void BeginSlowMotion(float realSeconds, float factor)
        {
            if (!(realSeconds > 0f) || !(factor > 0f) || factor >= 1f)
            {
                return;
            }
            _slowFactor = _slowLeft > 0f ? Math.Min(_slowFactor, factor) : factor;
            _slowLeft = Math.Max(_slowLeft, realSeconds);
            SlowMotionStarts++;
            Revision++;
        }

        /// <summary>立即结束慢放（设置关掉、离开世界）。</summary>
        public static void CancelSlowMotion()
        {
            if (_slowLeft > 0f)
            {
                _slowLeft = 0f;
                _slowFactor = 1f;
                Revision++;
            }
        }

        public static void SetDirectLocked(bool locked)
        {
            if (DirectLocked != locked)
            {
                DirectLocked = locked;
                Revision++;
            }
        }

        // ── 推进 ────────────────────────────────────────────────────────────────

        /// <summary>本帧应执行多少个固定模拟步。暂停时 0（累计量保留，继续后不丢零头）；超长帧按 clock.max_frame_seconds 截断；
        /// 步数超过 clock.max_steps_per_frame 时丢弃多余部分（记入 <see cref="DroppedSteps"/>）。
        /// <paramref name="tickLimit"/>：最多推进到第几步（自检用来精确停在同一步；正式流程不传）。</summary>
        public static int Advance(float realDt, long tickLimit = long.MaxValue)
        {
            if (Paused)
            {
                FrameScaledDt = 0f;
                LastFrameSteps = 0;
                return 0;
            }
            float dt = realDt < 0f ? 0f : (realDt > _maxFrameSeconds ? _maxFrameSeconds : realDt);
            if (_slowLeft > 0f)
            {
                // FG2-FW-04：这一帧里还在慢放的那一段按慢放倍率算，其余照常（慢放结束的那一帧不整帧变慢）。
                float slowPart = Math.Min(dt, _slowLeft);
                _slowLeft -= slowPart;
                FrameScaledDt = (slowPart * _slowFactor + (dt - slowPart)) * EffectiveSpeed;
                if (_slowLeft <= 0f)
                {
                    _slowLeft = 0f;
                    _slowFactor = 1f;
                    Revision++;
                }
            }
            else
            {
                FrameScaledDt = dt * EffectiveSpeed;
            }
            _accumulator += FrameScaledDt;
            double step = 1.0 / StepHz;
            int n = (int)Math.Floor(_accumulator / step + 1e-9);
            if (n > _maxStepsPerFrame)
            {
                DroppedSteps += n - _maxStepsPerFrame;
                n = _maxStepsPerFrame;
                _accumulator = step * n; // 丢弃多余部分：下面减掉 n 步后剩 0。
            }
            if (tickLimit != long.MaxValue && Ticks + n > tickLimit)
            {
                n = (int)Math.Max(0, tickLimit - Ticks);
            }
            _accumulator = Math.Max(0.0, _accumulator - n * step);
            LastFrameSteps = n;
            return n;
        }

        /// <summary>本帧已由 <see cref="Advance"/> 批出、但因为步内触发了暂停（如紧急通知自动暂停）而没有执行的步数退回累计量：
        /// 暂停停在触发它的那一步，与帧率 / 倍速无关；继续后这些步照常执行，不丢时间。</summary>
        public static void RefundSteps(int count)
        {
            if (count <= 0)
            {
                return;
            }
            _accumulator += count * (1.0 / StepHz);
            LastFrameSteps = Math.Max(0, LastFrameSteps - count);
        }

        /// <summary>一个模拟步执行完毕：推进时间轴并写回存档域（每步写 4 个字段，O(1)）。</summary>
        public static void CommitStep(CampaignState state)
        {
            Ticks++;
            WriteTo(state);
        }

        public static void WriteTo(CampaignState state)
        {
            if (state == null)
            {
                return;
            }
            state.Clock ??= new GameClockState();
            state.Clock.Ticks = Ticks;
            state.Clock.StepHz = StepHz;
            state.Clock.GameSeconds = GameSeconds;
            state.Clock.Day = DayOf(GameSeconds);
            // 战役的“游戏内经过时长”（存档卡“游戏时长”、任务日志“战役时间”、目标完成时刻、胜利页完成时间）此前没有任何写入方，
            // 恒为 0；统一时钟接入后按游戏时间写（与倍速无关、与观察无关，确定性）。
            state.PlaySeconds = (float)GameSeconds;
        }

        // ── 会话 ────────────────────────────────────────────────────────────────

        /// <summary>接到一个战役（新建或读档）：读调参，从存档恢复时间轴。存档的步长频率与当前不同时按游戏秒换算（不丢时间）。
        /// 暂停与倍速不进存档：读档后从 1x、未暂停开始（与 Demo 回菜单复位速度的纪律一致）。</summary>
        public static void Bind(CampaignState state)
        {
            ReloadTuning();
            ResetTransient();
            Ticks = 0;
            GameClockState c = state?.Clock;
            if (c != null)
            {
                if (c.StepHz == StepHz && c.Ticks > 0)
                {
                    Ticks = c.Ticks;
                }
                else if (c.GameSeconds > 0)
                {
                    Ticks = (long)Math.Round(c.GameSeconds * StepHz);
                }
            }
            WriteTo(state);
        }

        /// <summary>
        /// 自检专用：把统一时钟往后拨 <paramref name="ticks"/> 步，等于“读一个更晚时刻的存档”——不执行中间的模拟步。
        /// 只在中间没有待发生事件的空档里用（例如突袭导演的筹备期、开局宽限期），正式流程从不调用。
        /// </summary>
        public static void SkipForTests(CampaignState state, long ticks)
        {
            if (ticks <= 0)
            {
                return;
            }
            Ticks += ticks;
            WriteTo(state);
            Revision++;
        }

        /// <summary>离开世界（回主菜单）或自检之间：时间轴归零，速度 1x、未暂停、不锁。</summary>
        public static void ResetSession()
        {
            ResetTransient();
            Ticks = 0;
        }

        private static void ResetTransient()
        {
            Speed = 1f;
            Paused = false;
            DirectLocked = false;
            _slowLeft = 0f;
            _slowFactor = 1f;
            _accumulator = 0;
            FrameScaledDt = 0f;
            LastFrameSteps = 0;
            Revision++;
        }

        /// <summary>重读 clock.* 调参（表缺失时用规格初值并告警，不静默）。</summary>
        public static void ReloadTuning()
        {
            StepHz = Math.Max(1, (int)Math.Round(Tuning("clock.sim_step_hz", 60f)));
            _maxStepsPerFrame = Math.Max(1, (int)Math.Round(Tuning("clock.max_steps_per_frame", 12f)));
            _maxFrameSeconds = Math.Max(0.02f, Tuning("clock.max_frame_seconds", 0.25f));
            _daySeconds = Math.Max(1.0, Tuning("clock.day_seconds", 1200f));
            _startHour = Tuning("clock.start_hour", 6f);
        }

        public static float TuningOr(string id, float fallback) => Tuning(id, fallback);

        private static float Tuning(string id, float fallback)
        {
            if (GridContent.TryGetTuning(id, out float v))
            {
                return v;
            }
            Log.Warning($"[GameClock] 调参 {id} 缺失（fg.TbHomeTuning），暂用规格初值 {fallback}。");
            return fallback;
        }

        // ── 游戏日 ──────────────────────────────────────────────────────────────

        public static double DaySeconds => _daySeconds;

        /// <summary>第几个游戏日（从 1 起）。</summary>
        public static int DayOf(double gameSeconds)
        {
            double sinceMidnight = gameSeconds + _startHour / 24.0 * _daySeconds;
            return (int)Math.Floor(sinceMidnight / _daySeconds) + 1;
        }

        /// <summary>当天第几分钟（0～1439；1x 下 1 游戏小时 = day_seconds / 24 真实秒）。</summary>
        public static int MinuteOfDay(double gameSeconds)
        {
            double sinceMidnight = gameSeconds + _startHour / 24.0 * _daySeconds;
            double frac = sinceMidnight / _daySeconds - Math.Floor(sinceMidnight / _daySeconds);
            return Math.Min(24 * 60 - 1, (int)Math.Floor(frac * 24 * 60 + 1e-6));
        }

        /// <summary>FG7-ENV-01：当天的时刻（游戏小时，0 ≤ h &lt; 24，带小数；昼夜光照按它连续变化）。</summary>
        public static double HourOfDay(double gameSeconds)
        {
            double sinceMidnight = gameSeconds + _startHour / 24.0 * _daySeconds;
            double frac = sinceMidnight / _daySeconds - Math.Floor(sinceMidnight / _daySeconds);
            return Math.Max(0.0, Math.Min(24.0 - 1e-9, frac * 24.0));
        }

        /// <summary>FG7-ENV-01：第 <paramref name="day"/> 日 <paramref name="hour"/> 点对应的游戏秒（日历按日排时间轴用；第 1 日开局前的时刻为负）。</summary>
        public static double SecondsAt(int day, double hour) => ((day - 1) + hour / 24.0) * _daySeconds - _startHour / 24.0 * _daySeconds;

        /// <summary>1 游戏小时是多少游戏秒（= day_seconds / 24）。</summary>
        public static double HourSeconds => _daySeconds / 24.0;

        /// <summary>FG7-ENV-01：当天时刻（游戏小时）写成“HH:MM”（日历时间轴上的事件时刻）。</summary>
        public static string FormatHour(double hour)
        {
            int m = Math.Max(0, Math.Min(24 * 60 - 1, (int)Math.Floor(hour * 60.0 + 1e-4)));
            return (m / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (m % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        public static string FormatHhMm(double gameSeconds)
        {
            int m = MinuteOfDay(gameSeconds);
            return (m / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (m % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>“第 N 日 HH:MM”（FG13：时间写"第 N 日 HH:MM"）。</summary>
        public static string FormatDayTime(double gameSeconds) =>
            GameText.Format("ui.world.day_time", DayOf(gameSeconds).ToString(CultureInfo.InvariantCulture), FormatHhMm(gameSeconds));

        /// <summary>一段游戏时长换成"X 小时 Y 分（游戏时间）"（ETA 用，向上取整到游戏分钟；1 游戏分钟 = day_seconds / 1440 真实秒）。</summary>
        public static string FormatGameDuration(double seconds)
        {
            int minutes = Math.Max(1, (int)Math.Ceiling(Math.Max(0.0, seconds) / (_daySeconds / (24.0 * 60.0)) - 1e-6));
            return GameText.Format("ui.world.eta", (minutes / 60).ToString(CultureInfo.InvariantCulture), (minutes % 60).ToString(CultureInfo.InvariantCulture));
        }
    }
}
