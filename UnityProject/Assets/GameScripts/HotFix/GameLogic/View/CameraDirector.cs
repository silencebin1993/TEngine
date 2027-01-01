using GameLogic.Battle;
using GameLogic.Campaign.Feedback;
using GameLogic.Core;
using GameLogic.Settings;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View
{
    /// <summary>镜头状态。M2-01 只有这三个，不做电影级轨迹。</summary>
    public enum ViewMode : byte
    {
        /// <summary>战略视角：自由平移与缩放，不跟随任何单位。</summary>
        Strategy = 0,
        /// <summary>过渡：镜头正在两个视角之间移动，此期间冻结全部玩法输入。</summary>
        Transition = 1,
        /// <summary>直控：跟随当前受控实体。</summary>
        Direct = 2,
    }

    /// <summary>
    /// 战略相机状态机（M2-01）。
    ///
    /// 三条设计要点，每条都对应一个验收项：
    /// <list type="number">
    /// <item><b>不传送实体、不重载场景。</b>本类只写 <c>Camera.transform</c>，
    /// 一个字都不碰模拟状态——切视角是镜头的事，跟单位在哪、归谁控制无关。</item>
    /// <item><b>不产生双重输入。</b>每帧第一件事就是把 <see cref="InputRouter.Scope"/>
    /// 设成当前状态对应的域，过渡期设成 <see cref="InputScope.None"/>。
    /// 玩法层与 UI 都从 <see cref="InputRouter"/> 取输入，所以"冻结"是结构性的。</item>
    /// <item><b>无效目标回退战略视角。</b>直控状态每帧校验锚点，受控实体没了就自动转战略，
    /// 而不是把镜头留在一个已经不存在的东西上。</item>
    /// </list>
    ///
    /// **不是 GameModule**：它必须在暂停期间继续运行（M2-01 要求暂停时能选择目标），
    /// 而 <c>CellStageFlow.Update</c> 的暂停早退会把整个 <c>_hub</c> 一起冻住。
    /// 因此由 CellStageFlow 在早退**之前**显式驱动，与它之前内联 <c>FollowCamera</c> 的位置一致。
    /// </summary>
    public sealed class CameraDirector
    {
        // ── 跟随 ──
        /// <summary>直控跟随的指数平滑系数。沿用改造前 FollowCamera 的手感，不借机改数值。</summary>
        private const float DirectFollowLambda = 8f;

        /// <summary>过渡时长。够看清"镜头在移动"，又不至于让人等——M2-01 非目标里写明不做电影级轨迹。
        /// FG1-SIG-03：与信号接入的过渡是同一个 0.35 秒（FGR-SIG-031），读同一行调参（fg.TbHomeTuning signal.uplink.transition_seconds），
        /// 调表后镜头与接入提交不会分叉；没加载 fg 表的场合（旧细胞阶段）用初值。</summary>
        public static float TransitionSeconds => math.max(0f, Tune("signal.uplink.transition_seconds", DefaultTransitionSeconds));

        private const float DefaultTransitionSeconds = 0.35f;

        /// <summary>单帧步长上限（约 20fps 的一帧）。见 <see cref="Tick"/> 里的说明。</summary>
        private const float MaxStepSeconds = 0.05f;

        // ── 战略视角 ──
        private const float StrategyPanSpeed = 28f;
        private const float StrategyEdgePanMargin = 8f;
        // FG0-ARCH-01 修复：战略缩放范围入表（fg.TbHomeTuning camera.zoom_*），缺表时回落 Demo 初值。
        // 旧细胞阶段等没加载 fg 表的场合静默用初值（不刷告警；表内有没有这三行由 FgWorldSimSelfCheck A 段断言）。
        /// <summary>FG3-GEN-01：战略视角已缩到最远时继续拉远（跨模块事件，战略地图订阅后打开——连续缩放到世界地图，FGR-GEN-080）。</summary>
        public const string ZoomOutOverflowEvent = "Camera.ZoomOutOverflow";
        /// <summary>自检读点：发出“缩到最远后继续拉远”的次数。</summary>
        public static int ZoomOverflowCount { get; private set; }
        private int _zoomOverflow;
        private float _lastZoomAt = -10f;
        private bool _gestureReachedMax;

        /// <summary>战略缩放上限（战略地图打开时据此选初始比例）。</summary>
        public static float MaxStrategyOrthographicSize => MaxOrthographicSize;

        private static float MinOrthographicSize => Tune("camera.zoom_min_ortho", 8f);
        private static float MaxOrthographicSize => math.max(MinOrthographicSize, Tune("camera.zoom_max_ortho", 46f));
        private static float ZoomStep => Tune("camera.zoom_step", 3.5f);

        private static float Tune(string id, float fallback) =>
            GameLogic.Campaign.Grid.GridContent.TryGetTuning(id, out float v) ? v : fallback;
        /// <summary>战略平移允许越出场地边界的余量，让玩家能看清贴边的单位。</summary>
        private const float StrategyBoundsPadding = 6f;

        /// <summary>
        /// ER2-INPUT-01：直控锚点来源。原先硬编码问 <c>SimBridge</c>，只有细胞阶段能用；
        /// 归还谷地没有 SimBridge（ER2-SCENE-01 明确裁决不接内核，见 <c>HomeValleyController</c>
        /// 类注释），改成委托后两边可以共用同一套镜头状态机而不互相耦合——CameraDirector
        /// 仍然"一个字都不碰模拟状态"（类注释设计要点第 1 条），只是把"哪个模拟"外部化。
        /// 返回 true 且给出锚点＝有可跟随的直控目标；false＝当前没有（回退战略视角）。
        /// </summary>
        public delegate bool DirectAnchorProvider(out float2 anchor);

        private Camera _camera;
        private DirectAnchorProvider _anchorProvider;
        private Vector3 _followOffset;
        private float _perspectiveDistance;
        private float _initialYawDeg;
        private float _arenaHalfExtent = 40f;
        private float _directOrthographicSize = 16f;
        /// <summary>FG1-HUD-01：接入视野的基准正交半高（绑定时给定）；实际 = 基准 × 设置“接入时镜头距离”（<see cref="DirectTargetSize"/>）。</summary>
        private float _directBaseSize = 16f;

        /// <summary>
        /// Phase 2 全尺度真高度缩放开关（默认 false，保障依赖固定距离缩 FOV 的既有镜头单测零回归）。
        /// 启用后滚轮推拉真实改变相机高度并平滑过渡俯仰角 35°→55°→72°→82°→88°，同时保留全部既有属性与 ZoomOutOverflowEvent。
        /// </summary>
        public bool TrueAltitudeZoom { get; set; }

        /// <summary>true 允许在 TrueAltitudeZoom 模式下滚轮平滑拉远至穿云（220~720m）与 3D 轨道星球（~1500m），并抑制战略图滚轮截胡。</summary>
        public bool EnableOrbitalZoom { get; set; }

        /// <summary>真高度模式下保持的最小远裁剪面（<=0 沿用旧值 260m；星球表面建议 1250m）。</summary>
        public float MinFarClipPlane { get; set; }

        /// <summary>可选连续地形高度采样委托（默认 null 时视焦点 Y=0，避免与模拟耦合）。</summary>
        public System.Func<float, float, float> GroundHeightProvider { get; set; }

        /// <summary>
        /// 真 3D 球面星球相机姿态提供器委托（仅在观察星球表面时注入，远征/室内/靶场/单测为 null 100% 零回归）。
        /// </summary>
        public delegate bool PlanetCameraRigProviderDelegate(
            Camera camera,
            float2 strategyFocus,
            float halfView,
            float? pitchOverrideDeg,
            float initialYawDeg,
            float dt,
            out Vector3 viewPosition,
            out Quaternion rotation,
            out float fovDeg,
            out float nearClip,
            out float farClip);

        public PlanetCameraRigProviderDelegate PlanetCameraRigProvider { get; set; }

        /// <summary>可选回调：当前是否处于太空轨道自由公转模式（由星球相机提供器驱动时抑制普通 WASD 平面平移）。</summary>
        public System.Func<bool> IsPlanetOrbitActiveProvider { get; set; }

        /// <summary>轨道星球缩放的最大等效半高（映射 EvaluateTrueAltitudeRig 至约 3800m 离地高度，完整俯瞰真 3D 球面星球）。</summary>
        public const float MaxOrbitalHalfView = 1650f;

        /// <summary>真高度模式下允许的最小等效半高（映射至约 6m 贴地微距）。</summary>
        public const float MinTrueAltitudeHalfView = 4f;

        /// <summary>可选一次性俯仰覆盖（供 GM 预设指定机位；玩家滚轮缩放时自动清除）。</summary>
        private float? _pitchOverrideDeg;

        /// <summary>当前模式下有效的战略缩放上限。</summary>
        public float EffectiveMaxStrategyHalfView =>
            (TrueAltitudeZoom && EnableOrbitalZoom && _camera != null && !_camera.orthographic)
                ? MaxOrbitalHalfView
                : MaxOrthographicSize;

        /// <summary>当前模式下有效的战略缩放下限。</summary>
        public float EffectiveMinStrategyHalfView =>
            (TrueAltitudeZoom && _camera != null && !_camera.orthographic)
                ? MinTrueAltitudeHalfView
                : MinOrthographicSize;

        /// <summary>按目标离地高度（米）反解对应的战略半高（供默认开局高度与 GM 机位预设精确定位）。</summary>
        public static float EvaluateHalfViewForAltitude(float targetAglMeters)
        {
            float want = Mathf.Clamp(targetAglMeters, 5f, 3850f);
            float lo = MinTrueAltitudeHalfView;
            float hi = MaxOrbitalHalfView;
            for (int i = 0; i < 28; i++)
            {
                float mid = 0.5f * (lo + hi);
                EvaluateTrueAltitudeRig(mid, out float dist, out float pitchDeg, out _);
                float agl = dist * Mathf.Sin(pitchDeg * Mathf.Deg2Rad);
                if (agl < want) lo = mid;
                else hi = mid;
            }
            return 0.5f * (lo + hi);
        }

        /// <summary>直接把战略镜头调整到指定离地高度（米）与可选俯仰角（供 GM 一键切换视角）。</summary>
        public bool SetStrategyAltitude(float targetAglMeters, float? targetPitchDeg = null)
        {
            if (_camera == null)
            {
                return false;
            }
            if (!TrueAltitudeZoom || _camera.orthographic)
            {
                SetStrategyView(_strategyFocus, Mathf.Clamp(targetAglMeters * 0.5f, MinOrthographicSize, MaxOrthographicSize));
                return true;
            }
            float halfView = EvaluateHalfViewForAltitude(targetAglMeters);
            _pitchOverrideDeg = targetPitchDeg.HasValue ? Mathf.Clamp(targetPitchDeg.Value, 12f, 89f) : (float?)null;
            _strategyOrthographicSize = math.clamp(halfView, EffectiveMinStrategyHalfView, EffectiveMaxStrategyHalfView);
            ClampStrategyFocus();
            ApplyViewSize(_strategyOrthographicSize, _strategyFocus);
            return true;
        }

        /// <summary>直接设定当前战略半高（供轨道点击俯冲或外部连续过渡使用）。</summary>
        public void SetStrategyHalfViewImmediate(float halfView)
        {
            _pitchOverrideDeg = null;
            _strategyOrthographicSize = math.clamp(halfView, EffectiveMinStrategyHalfView, EffectiveMaxStrategyHalfView);
            ClampStrategyFocus();
            if (_camera != null)
            {
                ApplyViewSize(_strategyOrthographicSize, _strategyFocus);
            }
        }

        private ViewMode _mode = ViewMode.Direct;
        /// <summary>过渡结束后要进入的状态。过渡本身不是稳定态，一定有去处。</summary>
        private ViewMode _pendingMode = ViewMode.Direct;
        private float _transitionRemaining;
        private Vector3 _transitionFrom;
        private Vector3 _transitionTo;
        private float2 _transitionFromFocus;
        private float2 _transitionToFocus;
        private float _transitionFromSize;
        private float _transitionToSize;
        /// <summary>FG0-ARCH-01：本次过渡的时长（视角切换 0.35 秒；镜头飞跃 camera.fly_seconds）。</summary>
        private float _transitionDuration = DefaultTransitionSeconds;

        /// <summary>FG0-ARCH-01：矩形平移边界（星球表面按已探索范围给出）。未设置时沿用以原点为中心的方形 <see cref="_arenaHalfExtent"/>。</summary>
        private bool _hasRectBounds;
        private float2 _boundsMin;
        private float2 _boundsMax;

        /// <summary>战略视角的注视点（世界 XZ）。进入战略时从当前镜头继承，之后由玩家平移。</summary>
        private float2 _strategyFocus;
        /// <summary>真球模式下直控视角的逻辑平面焦点（杜绝从球面相机位置反算平面 XZ 造成二次缩距漂移）。</summary>
        private float2 _directFocus;
        private float _strategyOrthographicSize = 28f;

        private bool UsePlanetCameraRig =>
            TrueAltitudeZoom && PlanetCameraRigProvider != null && _camera != null && !_camera.orthographic;

        /// <summary>当前是否正由真 3D 球面星球相机提供器驱动（供 WorldView.PlanetFocusCell 读取精确逻辑焦点）。</summary>
        public bool IsUsingPlanetCameraRig => UsePlanetCameraRig;

        /// <summary>当前生效的逻辑 2D 平面焦点（直控读 _directFocus，战略读 _strategyFocus）。</summary>
        public float2 ActiveLogicalFocus => _mode == ViewMode.Direct ? _directFocus : _strategyFocus;

        /// <summary>上一帧叠加在相机上的震屏偏移，下一帧开头先撤掉。</summary>
        private Vector3 _appliedShake;
        /// <summary>FG13-END-02：演出镜头（<see cref="Narrative.CutsceneCamera"/>）叠上去之前的旋转；<see cref="_tilted"/> = 本帧叠过。</summary>
        private Quaternion _baseRotation;
        private bool _tilted;
        private float _lastStepDt;

        public ViewMode Mode => _mode;
        public bool InTransition => _mode == ViewMode.Transition;
        /// <summary>FG1-SIG-03：过渡结束后要进入的视角（不在过渡中时等于 <see cref="Mode"/>）。信号接入服务据此判断玩家是不是在接入途中又拉回了战略。</summary>
        public ViewMode TransitionTarget => _mode == ViewMode.Transition ? _pendingMode : _mode;
        /// <summary>FG1-SIG-03：镜头是否停在 / 正在去直控视角。</summary>
        public bool HeadingDirect => _mode == ViewMode.Direct || (_mode == ViewMode.Transition && _pendingMode == ViewMode.Direct);
        public float2 StrategyFocus => _strategyFocus;
        public float OrthographicSize => _camera != null ? _camera.orthographicSize : 0f;
        /// <summary>FG0-ARCH-01：战略视角的缩放（全局镜头按地点记忆 / 恢复）。</summary>
        public float StrategyOrthographicSize => _strategyOrthographicSize;
        public bool IsBound => _camera != null;
        /// <summary>FG0-ARCH-01：当前生效的平移边界（自检用）。</summary>
        public float2 BoundsMin => _hasRectBounds ? _boundsMin : new float2(-_arenaHalfExtent - StrategyBoundsPadding);
        public float2 BoundsMax => _hasRectBounds ? _boundsMax : new float2(_arenaHalfExtent + StrategyBoundsPadding);
        public int FlightCount { get; private set; }

        /// <summary>FG0-ARCH-01：镜头用的真实帧时间来源（默认 <see cref="Time.unscaledDeltaTime"/>）。batchmode 自检在同一编辑器帧里
        /// 连续驱动几千帧，Unity 的 unscaledDeltaTime 不变，注入固定值才能让过渡按帧真实走完。</summary>
        public static System.Func<float> RealDeltaTime = () => Time.unscaledDeltaTime;

        /// <summary>本局累计的模式切换次数。验收用，确认"一次请求只切一次"。</summary>
        public int ModeChangeCount { get; private set; }

        /// <summary>细胞阶段既有调用点：直接传 SimBridge，内部包一层委托。行为与改造前逐字节一致
        /// （起始态仍是 Direct）——不改动 CellStageFlow 的调用现场。</summary>
        public void Bind(Camera camera, SimBridge sim, Vector3 followOffset, float arenaHalfExtent)
        {
            Bind(camera,
                (out float2 anchor) =>
                {
                    if (sim != null && sim.Running &&
                        sim.TryGetPresentationAnchor(out anchor, out bool hasControlled) && hasControlled)
                    {
                        return true;
                    }
                    anchor = float2.zero;
                    return false;
                },
                followOffset, arenaHalfExtent, startInStrategy: false);
        }

        /// <summary>ER2-INPUT-01 通用入口：不依赖 SimBridge，任何"能报出一个直控锚点"的场景
        /// 都能接（归还谷地的 <see cref="GameLogic.Campaign.Regions.HomeValleyMachineMarker"/> 即是一例）。
        /// <paramref name="startInStrategy"/>：归还谷地没有"默认应该直控谁"的天然答案（多台平等机器，
        /// 不是单一玩家本体），一进场从 Strategy 开始是确定性安全态，与"无效目标回退 Strategy"
        /// 同一原则（AC-CTL-006）；细胞阶段沿用原有"进场即直控玩家本体"，见上方重载。</summary>
        public void Bind(Camera camera, DirectAnchorProvider anchorProvider, Vector3 followOffset,
            float arenaHalfExtent, bool startInStrategy, float? initialDirectOrthographicSize = null)
        {
            _camera = camera;
            _anchorProvider = anchorProvider;
            _appliedShake = Vector3.zero; // 新绑定的相机上没有本类叠过的偏移。
            _tilted = false;
            _followOffset = followOffset;
            _perspectiveDistance = 0f;
            _initialYawDeg = _camera != null ? _camera.transform.eulerAngles.y : 0f;
            if (_camera != null && !_camera.orthographic)
            {
                // 保持弱透视：最远视野使用绑定时的视角，拉近只收窄视角，焦点与平移坐标不变。
                float halfView = math.max(MaxOrthographicSize, _camera.orthographicSize);
                _perspectiveDistance = math.max(followOffset.magnitude,
                    halfView / Mathf.Tan(_camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
                _followOffset = -_camera.transform.forward * _perspectiveDistance;
                _camera.farClipPlane = math.max(_camera.farClipPlane, _perspectiveDistance + halfView * 2f);
            }
            _arenaHalfExtent = math.max(1f, arenaHalfExtent);
            _hasRectBounds = false;
            if (_camera != null)
            {
                // 归还谷地进场时相机是战略远景尺寸（见 startInStrategy 分支），直接拿来当"直控该用
                // 多大视野"没有意义——显式给一个贴身尺寸；细胞阶段不传，沿用改造前"就用当前相机尺寸"
                // 的行为（进场即直控玩家本体，此刻相机尺寸本来就是直控惯用值）。
                _directOrthographicSize = initialDirectOrthographicSize ?? _camera.orthographicSize;
                _directBaseSize = _directOrthographicSize;
            }

            _mode = startInStrategy ? ViewMode.Strategy : ViewMode.Direct;
            _pendingMode = _mode;
            _transitionRemaining = 0f;
            ModeChangeCount = 0;
            _strategyFocus = float2.zero;
            if (startInStrategy && _camera != null)
            {
                _pitchOverrideDeg = null;
                _strategyOrthographicSize = math.clamp(_camera.orthographicSize, EffectiveMinStrategyHalfView, EffectiveMaxStrategyHalfView);
                ClampStrategyFocus();
                _camera.transform.position = BinGames.Sim.ViewOrigin.ToView(StrategyCameraPosition());
                ApplyViewSize(_strategyOrthographicSize, _strategyFocus);
            }
            InputRouter.SetScope(_mode == ViewMode.Strategy ? InputScope.Strategy : InputScope.Direct);
        }

        public void Unbind() => Unbind(resetInput: true);

        /// <summary>FG0-ARCH-01：全局镜头在地点之间切换时解绑但不复位输入（模态 / 建造上下文属于玩家当前的界面状态，不因镜头换地点而丢）。</summary>
        public void Unbind(bool resetInput)
        {
            if (_camera != null)
            {
                _camera.transform.position -= _appliedShake;
            }
            RestoreTilt();
            _appliedShake = Vector3.zero;
            _camera = null;
            _anchorProvider = null;
            PlanetCameraRigProvider = null;
            IsPlanetOrbitActiveProvider = null;
            _hasRectBounds = false;
            _strategyFollow = null;
            if (resetInput)
            {
                InputRouter.Reset();
            }
        }

        /// <summary>FG0-ARCH-01：设置矩形平移边界（世界坐标 XZ），立即把焦点钳进去。</summary>
        public void SetStrategyBounds(Vector2 min, Vector2 max)
        {
            _hasRectBounds = true;
            _boundsMin = new float2(math.min(min.x, max.x), math.min(min.y, max.y));
            _boundsMax = new float2(math.max(min.x, max.x), math.max(min.y, max.y));
            ClampStrategyFocus();
        }

        /// <summary>FG0-ARCH-01：直接设定战略视角（地点记忆恢复用，不做过渡）。</summary>
        public void SetStrategyView(float2 focus, float orthographicSize)
        {
            _strategyFocus = focus;
            _strategyOrthographicSize = math.clamp(orthographicSize, EffectiveMinStrategyHalfView, EffectiveMaxStrategyHalfView);
            ClampStrategyFocus();
            if (_camera != null && _mode == ViewMode.Strategy)
            {
                _camera.transform.position = BinGames.Sim.ViewOrigin.ToView(StrategyCameraPosition());
                ApplyViewSize(_strategyOrthographicSize, _strategyFocus);
            }
        }

        /// <summary>FG0-ARCH-01（FG17 FGR-GEN-080“点击任意位置或通知，镜头飞过去”）：用 <paramref name="seconds"/> 平滑飞到
        /// <paramref name="focus"/>。接入视角下先拉回战略并以目标为终点；过渡中改终点。返回 false = 没有绑定镜头。</summary>
        public bool FlyStrategyTo(float2 focus, float seconds)
        {
            if (_camera == null)
            {
                return false;
            }
            FlightCount++;
            if (_mode == ViewMode.Direct)
            {
                return RequestStrategy(focus);
            }
            float2 prevFocus = _strategyFocus;
            _strategyFocus = focus;
            ClampStrategyFocus();
            BeginTransition(ViewMode.Strategy, StrategyCameraPosition(), _strategyOrthographicSize, math.max(0.01f, seconds),
                explicitFromFocus: UsePlanetCameraRig ? prevFocus : (float2?)null,
                explicitToFocus: UsePlanetCameraRig ? _strategyFocus : (float2?)null);
            return true;
        }

        /// <summary>
        /// 每帧驱动。<paramref name="paused"/> 为 true 时玩法冻结，但镜头照常响应——
        /// 暂停下选择目标正是战略视角存在的意义之一。
        ///
        /// 用非缩放时间：调试加速或慢放时镜头手感不该跟着变。
        /// </summary>
        public void Tick(bool paused)
        {
            if (_camera == null || _anchorProvider == null)
            {
                return;
            }

            // ER8-CONTENT-01 屏幕震动：先撤掉上一帧叠上去的偏移，下面三种模式都读写“干净”的相机位置
            // （直控跟随从当前位置做平滑，偏移不撤掉会被当成起点吃进去，越积越歪）。
            _camera.transform.position -= _appliedShake;
            _appliedShake = Vector3.zero;
            RestoreTilt();

            // 钳制单帧步长。一次卡顿、一个断点、或加载后的第一帧都可能给出很大的 dt，
            // 不钳的话整段过渡会被**一帧吃完**——玩家看到的是镜头闪现，而不是移动过去。
            // （这条不是假想：Editor 非 Play 下 unscaledDeltaTime 实测就远大于 TransitionSeconds，
            // 回归断言里的过渡一次 Tick 就收敛，正是同一个现象。）
            float dt = math.min(RealDeltaTime(), MaxStepSeconds);
            _lastStepDt = dt;
            PublishInputScope();
            ReadModeRequests();

            switch (_mode)
            {
                case ViewMode.Transition:
                    TickTransition(dt);
                    break;
                case ViewMode.Strategy:
                    TickStrategy(dt);
                    break;
                default:
                    TickDirect(dt, paused);
                    break;
            }
            // FG15-SYS-02（DEBT-FG0ARCH01-02）：浮动画面原点跟着镜头注视点走——离原点超过 camera.rebase_cells 才重设（整体平移根物体，O(根物体数)）。
            // 真球模式下直接按逻辑 2D 焦点驱动（防止镜头被球面折叠回半径 R 内永不触发重设）。
            if (UsePlanetCameraRig)
            {
                float2 lf = ActiveLogicalFocus;
                BinGames.Sim.ViewOrigin.Follow(lf.x, lf.y, Tune("camera.rebase_cells", 4096f));
            }
            else
            {
                Vector3 lookAt = BinGames.Sim.ViewOrigin.ToWorld(_camera.transform.position) - _followOffset;
                BinGames.Sim.ViewOrigin.Follow(lookAt.x, lookAt.z, Tune("camera.rebase_cells", 4096f));
            }

            // 最后统一叠加本帧震屏偏移（设置关闭时恒为零）。
            _appliedShake = ScreenShake.Sample(dt, _camera.orthographicSize, _camera.transform);
            // FG2-FW-04（FGR-FW-043）：反应首次触发的镜头轻推，与震屏同一套“撤掉上一帧、叠上本帧”的偏移（设置关闭时恒为零）。
            _appliedShake += CameraNudge.Sample(dt, _camera.orthographicSize, _camera.transform);
            _camera.transform.position += _appliedShake;
            // FG13-END-02（FGR-END-010“镜头转向天空”）：演出镜头只叠旋转，下一帧先撤掉（不累积、不改位置与缩放）。
            float tilt = Narrative.CutsceneCamera.Advance(dt);
            if (tilt > 0f)
            {
                _baseRotation = _camera.transform.rotation;
                Narrative.CutsceneCamera.NoteTilt(_camera, _baseRotation);
                _camera.transform.rotation = Narrative.CutsceneCamera.Apply(_baseRotation, tilt);
                _tilted = true;
            }
        }

        private void RestoreTilt()
        {
            if (_tilted && _camera != null)
            {
                _camera.transform.rotation = _baseRotation;
            }
            _tilted = false;
        }

        /// <summary>把输入所有权按当前状态发布出去。这是"过渡期间冻结冲突输入"的落点。</summary>
        private void PublishInputScope()
        {
            switch (_mode)
            {
                case ViewMode.Transition:
                    InputRouter.SetScope(InputScope.None);
                    break;
                case ViewMode.Strategy:
                    InputRouter.SetScope(InputScope.Strategy);
                    break;
                default:
                    InputRouter.SetScope(InputScope.Direct);
                    break;
            }
        }

        private void ReadModeRequests()
        {
            // 切视角是全局操作：战略下要能回直控，直控下要能拉远。过渡期间不接受
            // （ConsumeGlobalKeyDown 仍受模态 UI 约束，但不看 Scope，所以这里自己挡一次）。
            if (_mode == ViewMode.Transition)
            {
                return;
            }

            // FG1-SIG-03（FG01 第 5 章“战略暂停中发起接入：可以选择目标并确认，恢复运行后完成过渡”）：战略暂停本身不挡接入 / 退出键，
            // 只有真正的面板模态（确认框、暂停菜单……）才挡。暂停中发起的接入由信号接入服务挂起，恢复运行后才开始过渡。
            if (InputRouter.ConsumeGlobalAction(GameActionId.ToggleCameraView,
                    allowDuringModal: InputRouter.StrategicPause && !InputRouter.PanelModalOpen))
            {
                // FG6-DEF-01（FGR-DEF-005）：信号在炮塔里时，接入 / 退出接入键 = 离开炮塔（炮塔不能移动，镜头留在战略视角）。
                if (_mode == ViewMode.Strategy && Campaign.Defense.TurretUplink.IsActive)
                {
                    Campaign.Defense.TurretUplink.Leave(Campaign.CampaignSession.Current);
                    return;
                }
                if (_mode == ViewMode.Direct)
                {
                    RequestStrategy();
                }
                else
                {
                    RequestDirect();
                }
            }
        }

        /// <summary>请求进入战略视角。已在战略或正在过渡时忽略，不会叠加。</summary>
        public bool RequestStrategy() => RequestStrategy(null);

        /// <summary>请求进入战略视角，并让过渡直接落到 <paramref name="focus"/>（FG0-UX-01 通知定位：
        /// 接入视角下点通知，镜头要拉回战略并飞到事件位置，而不是停在自己机器上方）。
        /// <paramref name="focus"/> 为空时从当前镜头继承注视点。</summary>
        public bool RequestStrategy(float2? focus)
        {
            if (_camera == null || _mode == ViewMode.Strategy || _mode == ViewMode.Transition)
            {
                return false;
            }

            // 从当前镜头继承注视点，避免"拉远的瞬间画面跳到别处"；真球模式下直接使用逻辑 _directFocus 杜绝反算漂移。
            float2 fromFocus;
            if (UsePlanetCameraRig)
            {
                fromFocus = _directFocus;
            }
            else
            {
                Vector3 pos = BinGames.Sim.ViewOrigin.ToWorld(_camera.transform.position);
                fromFocus = new float2(pos.x - _followOffset.x, pos.z - _followOffset.z);
            }
            _strategyFocus = focus ?? fromFocus;
            _directOrthographicSize = _camera.orthographicSize;
            ClampStrategyFocus();
            BeginTransition(ViewMode.Strategy, StrategyCameraPosition(), _strategyOrthographicSize,
                explicitFromFocus: UsePlanetCameraRig ? fromFocus : (float2?)null,
                explicitToFocus: UsePlanetCameraRig ? _strategyFocus : (float2?)null);
            return true;
        }

        /// <summary>
        /// 请求回到直控视角。没有有效受控实体时**拒绝**并停在战略视角——
        /// 这正是"无效目标回退战略视角"的另一半：不只是自动退出，也不许手动切回一个不存在的目标。
        /// </summary>
        /// <summary>
        /// 回直控前的"重新拿一具身体"钩子（2026-09-14）。由 <c>CellStageFlow</c> 注入。
        ///
        /// 战略视角下玩家是**放下意识**的（场上没有任何 <c>IntentSource.Player</c> 单位，
        /// 这样本体也能被框选和下令）。于是按 M 回直控时必须先重新接管一具，
        /// 否则 <see cref="TryGetDirectAnchor"/> 找不到锚点，直接被拒。
        ///
        /// 钩子放在这里而不是让镜头自己去碰模拟：本类的既定纪律是"一个字都不碰模拟状态"
        /// （M2-01 设计要点第 1 条）。它只负责问一句"能给我一个目标吗"，怎么拿是玩法层的事。
        /// 返回 false = 真的没有可接管的身体，照常拒绝并停在战略视角。
        /// </summary>
        public System.Func<bool> EnsureDirectTarget;

        public bool RequestDirect()
        {
            if (_camera == null || _mode == ViewMode.Direct || _mode == ViewMode.Transition)
            {
                return false;
            }
            if (!TryGetDirectAnchor(out float2 anchor))
            {
                // 放下意识之后没有受控实体是**正常状态**，不是异常——先请玩法层接管一具再试。
                if (EnsureDirectTarget == null || !EnsureDirectTarget() ||
                    !TryGetDirectAnchor(out anchor))
                {
                    return false;
                }
            }

            float2 fromFocus = _strategyFocus;
            _directFocus = anchor;
            BeginTransition(ViewMode.Direct, CameraPositionFor(anchor), DirectTargetSize,
                explicitFromFocus: UsePlanetCameraRig ? fromFocus : (float2?)null,
                explicitToFocus: UsePlanetCameraRig ? anchor : (float2?)null);
            return true;
        }

        /// <summary>把战略视角的注视点对准某个世界坐标（选中单位、事件提示等）。</summary>
        public void FocusStrategyOn(float2 worldPosition)
        {
            _strategyFocus = worldPosition;
            ClampStrategyFocus();
            // 正在拉回战略视角的过渡里改焦点：过渡终点跟着改，不在落地时再“跳”一下。
            if (_camera != null && _mode == ViewMode.Transition && _pendingMode == ViewMode.Strategy)
            {
                _transitionTo = StrategyCameraPosition();
                _transitionToFocus = _strategyFocus;
            }
        }

        private void BeginTransition(ViewMode target, Vector3 targetPosition, float targetSize, float duration = -1f,
            float2? explicitFromFocus = null, float2? explicitToFocus = null)
        {
            if (duration < 0f)
            {
                duration = TransitionSeconds;
            }
            _pendingMode = target;
            _mode = ViewMode.Transition;
            _transitionDuration = duration;
            _transitionRemaining = duration;
            _transitionFrom = BinGames.Sim.ViewOrigin.ToWorld(_camera.transform.position); // FG15-SYS-02：过渡端点存世界坐标，写镜头时再减原点
            _transitionTo = targetPosition;
            _transitionFromFocus = explicitFromFocus ?? new float2(_transitionFrom.x - _followOffset.x, _transitionFrom.z - _followOffset.z);
            _transitionToFocus = explicitToFocus ?? new float2(targetPosition.x - _followOffset.x, targetPosition.z - _followOffset.z);
            _transitionFromSize = _camera.orthographicSize;
            _transitionToSize = targetSize;
            // 过渡一开始就把输入收走，不等下一帧——否则按下切换键的那一帧仍会漏一次玩法输入。
            InputRouter.SetScope(InputScope.None);
        }

        private void TickTransition(float dt)
        {
            _transitionRemaining -= dt;
            float t = _transitionRemaining <= 0f
                ? 1f
                : 1f - math.saturate(_transitionRemaining / _transitionDuration);
            // smoothstep：两端速度为零，不做更花的曲线（非目标：不做电影级轨迹）。
            float eased = t * t * (3f - 2f * t);

            // 目标端持续重算：过渡到直控的这 0.35 秒里受控实体还在动，
            // 用固定终点会让镜头落地时再"抽"一下。
            if (_pendingMode == ViewMode.Direct && TryGetDirectAnchor(out float2 anchor))
            {
                _transitionTo = CameraPositionFor(anchor);
                _transitionToFocus = anchor;
            }
            else if (_pendingMode == ViewMode.Strategy)
            {
                _transitionToFocus = _strategyFocus;
            }

            float targetViewSize = Mathf.Lerp(_transitionFromSize, _transitionToSize, eased);
            if (TrueAltitudeZoom && !_camera.orthographic)
            {
                float2 focusNow = math.lerp(_transitionFromFocus, _transitionToFocus, eased);
                if (_pendingMode == ViewMode.Direct)
                {
                    _directFocus = focusNow;
                }
                ApplyViewSize(targetViewSize, focusNow);
            }
            else
            {
                _camera.transform.position = BinGames.Sim.ViewOrigin.ToView(Vector3.Lerp(_transitionFrom, _transitionTo, eased));
                ApplyViewSize(targetViewSize);
            }

            if (_transitionRemaining > 0f)
            {
                return;
            }

            // 过渡落地。目标若在这期间失效（受控实体死了），直接落到战略视角，不留悬空状态。
            if (_pendingMode == ViewMode.Direct && !TryGetDirectAnchor(out _))
            {
                _pendingMode = ViewMode.Strategy;
                _strategyOrthographicSize = math.clamp(
                    _strategyOrthographicSize, MinOrthographicSize, MaxOrthographicSize);
                ApplyViewSize(_strategyOrthographicSize);
            }

            _mode = _pendingMode;
            ModeChangeCount++;
            PublishInputScope();
        }

        private void TickDirect(float dt, bool paused)
        {
            if (!TryGetDirectAnchor(out float2 anchor))
            {
                // 受控实体没了：自动退回战略视角，镜头停在最后的有效位置而不是跟着一个空目标。
                RequestStrategyFromLostTarget();
                return;
            }

            // FG15-UX-01（FGR-SYS-020 控制“接入时的鼠标灵敏度”）：光标离开屏幕中央死区后，镜头朝光标方向前探（看得到瞄准方向更远处）；
            // 力度 = 设置倍率，0 = 关。光标在中央死区里（点自己身边的目标）时镜头不动。
            if (InputRouter.TryGetPointer(InputScope.Direct, out Vector3 pointer) && Screen.width > 0 && Screen.height > 0)
            {
                anchor += UplinkLookAhead(new Vector2(pointer.x / Screen.width * 2f - 1f, pointer.y / Screen.height * 2f - 1f),
                    _camera.orthographicSize, GameSettings.UplinkMouseSensitivity);
            }
            // 暂停时不做平滑推进——dt 照常流逝会让镜头在"冻结的世界"里继续爬。
            // FG1-HUD-01：跟随力度 = 原平滑系数 × 设置“接入时跟随力度”；视野向“基准 × 接入时镜头距离”靠拢（设置改了立即生效，同一套平滑）。
            float k = paused ? 1f : 1f - math.exp(-DirectFollowLambda * GameSettings.UplinkFollowStrength * dt);
            float nextViewSize = Mathf.Lerp(_camera.orthographicSize, DirectTargetSize, k);
            if (UsePlanetCameraRig)
            {
                // 真球模式下直接平滑逻辑 2D 焦点，杜绝从球面相机位置反推平面焦点导致的径向缩距漂移
                _directFocus = paused ? anchor : math.lerp(_directFocus, anchor, k);
                ApplyViewSize(nextViewSize, _directFocus);
            }
            else
            {
                Vector3 want = CameraPositionFor(anchor);
                _camera.transform.position = BinGames.Sim.ViewOrigin.ToView(paused ? want : Vector3.Lerp(BinGames.Sim.ViewOrigin.ToWorld(_camera.transform.position), want, k));
                ApplyViewSize(nextViewSize);
            }
            _directOrthographicSize = _camera.orthographicSize;
        }

        /// <summary>FG15-UX-01：接入镜头前探量（世界 xz 偏移）。<paramref name="pointerNorm"/> = 光标在屏幕上的位置（-1～1）；
        /// 死区（半径 0.6）内为 0，到屏幕边缘线性增到 正交半高 × 0.25 × 灵敏度。纯函数，自检直接断言。</summary>
        public static float2 UplinkLookAhead(Vector2 pointerNorm, float orthoSize, float sensitivity)
        {
            const float deadZone = 0.6f;
            const float maxLead = 0.25f;
            float len = Mathf.Min(1f, pointerNorm.magnitude);
            if (sensitivity <= 0f || len <= deadZone)
            {
                return float2.zero;
            }
            Vector2 dir = pointerNorm.normalized * ((len - deadZone) / (1f - deadZone) * orthoSize * maxLead * sensitivity);
            return new float2(dir.x, dir.y);
        }

        /// <summary>FG1-HUD-01：接入视野的目标正交半高 = 基准 × 设置“接入时镜头距离”（钳在 4 与战略缩放上限之间）。</summary>
        public float DirectTargetSize => math.clamp(_directBaseSize * GameSettings.UplinkCameraZoom, 4f, MaxOrthographicSize);

        /// <summary>FG1-HUD-01：跟随平滑系数（每秒；= 原手感 8 × 设置“接入时跟随力度”）。</summary>
        public static float DirectFollowRate => DirectFollowLambda * GameSettings.UplinkFollowStrength;

        private void RequestStrategyFromLostTarget()
        {
            if (UsePlanetCameraRig)
            {
                _strategyFocus = _directFocus;
                ClampStrategyFocus();
                BeginTransition(ViewMode.Strategy, StrategyCameraPosition(), _strategyOrthographicSize,
                    explicitFromFocus: _directFocus, explicitToFocus: _strategyFocus);
                return;
            }
            Vector3 pos = BinGames.Sim.ViewOrigin.ToWorld(_camera.transform.position);
            _strategyFocus = new float2(pos.x - _followOffset.x, pos.z - _followOffset.z);
            ClampStrategyFocus();
            BeginTransition(ViewMode.Strategy, StrategyCameraPosition(), _strategyOrthographicSize);
        }

        // ── FG1-HUD-01（FG13 第 5 节“跟随选中对象 F”；DEBT-FG0QA01-01）：战略视角下镜头跟随选中的机器 ──
        private System.Func<(bool Ok, float2 Position)> _strategyFollow;

        /// <summary>战略视角是否正在跟随选中的对象。</summary>
        public bool IsFollowing => _strategyFollow != null;
        /// <summary>自检读点：因为玩家平移 / 目标消失而自动停止跟随的次数。</summary>
        public int FollowStopCount { get; private set; }

        /// <summary>开始跟随：每帧取 <paramref name="target"/> 的位置，镜头注视点平滑追过去（与接入跟随同一平滑，不随设置）。返回 false = 没有绑定镜头。</summary>
        public bool StartFollow(System.Func<(bool Ok, float2 Position)> target)
        {
            if (_camera == null || target == null)
            {
                return false;
            }
            _strategyFollow = target;
            return true;
        }

        public void StopFollow()
        {
            if (_strategyFollow != null)
            {
                _strategyFollow = null;
                FollowStopCount++;
            }
        }

        private void TickStrategy(float dt)
        {
            bool planetOrbitActive = IsPlanetOrbitActiveProvider != null && IsPlanetOrbitActiveProvider();
            bool fromEdge = false;
            float2 pan = planetOrbitActive ? float2.zero : ReadPanInput(out fromEdge);
            if (math.lengthsq(pan) > 0f)
            {
                StopFollow(); // 玩家自己平移镜头 = 不再跟随（常规 RTS 手感）。
                // 平移速度随视野缩放：拉得越远，同样一次推屏移动的世界距离越大，否则远景下挪不动。
                // ER8-CONTENT-01：设置里的“镜头速度”与“边缘平移速度”此前零消费方，在这里生效。
                float panScale = (TrueAltitudeZoom && EnableOrbitalZoom)
                    ? Mathf.Clamp(_strategyOrthographicSize / 16f, 0.35f, 12.0f)
                    : (_strategyOrthographicSize / 16f);
                float speed = StrategyPanSpeed * panScale * GameSettings.CameraSpeedMultiplier
                              * (fromEdge ? GameSettings.EdgePanSpeedMultiplier : 1f);
                _strategyFocus += math.normalize(pan) * speed * dt;
                ClampStrategyFocus();
            }

            // FG0-UX-01：缩放走可重绑的“拉近 / 拉远”动作（默认滚轮上 / 下，可改成键盘键）。
            float scroll = InputRouter.GetZoomDelta(InputScope.Strategy);
            if (math.abs(scroll) > 0.001f)
            {
                bool trueAlt = TrueAltitudeZoom && _camera != null && !_camera.orthographic;
                float minHv = EffectiveMinStrategyHalfView;
                float maxHv = EffectiveMaxStrategyHalfView;
                if (trueAlt)
                {
                    _pitchOverrideDeg = null;
                }

                // 启用轨道穿云缩放时，滚轮连续平滑穿透云层直达 3D 星球，不触发战略图溢出截胡
                bool suppressOverflow = trueAlt && EnableOrbitalZoom;
                if (!suppressOverflow)
                {
                    // FG3-GEN-01（FGR-GEN-080 连续缩放）：已经停在最远缩放时，新的一次拉远累计 map.open_zoom_steps 次 → 切到战略地图。
                    float now = Time.unscaledTime;
                    bool sameGesture = now - _lastZoomAt < Tune("map.zoom_gesture_gap_seconds", 0.35f);
                    _lastZoomAt = now;
                    if (!sameGesture)
                    {
                        _gestureReachedMax = false;
                    }
                    bool atMaxBefore = _strategyOrthographicSize >= maxHv - 0.01f;
                    if (scroll < 0f && atMaxBefore && !_gestureReachedMax)
                    {
                        _zoomOverflow++;
                        if (_zoomOverflow >= math.max(1f, Tune("map.open_zoom_steps", 1f)))
                        {
                            _zoomOverflow = 0;
                            ZoomOverflowCount++;
                            TEngine.GameEvent.Send(ZoomOutOverflowEvent);
                        }
                    }
                    else if (scroll > 0f)
                    {
                        _zoomOverflow = 0;
                    }
                    _strategyOrthographicSize = math.clamp(
                        _strategyOrthographicSize - scroll * (trueAlt ? Mathf.Max(1.6f, _strategyOrthographicSize * 0.14f) : ZoomStep),
                        minHv, maxHv);
                    if (scroll < 0f && !atMaxBefore && _strategyOrthographicSize >= maxHv - 0.01f)
                    {
                        _gestureReachedMax = true; // 这一下刚滚到最远：同一串手势里接下来的拉远不冲进地图。
                    }
                }
                else
                {
                    // 对数式等比滚轮手感：贴地 6m 细微调焦，高空平滑冲破 220~720m 云海直达 1500m 轨道星球
                    float factor = Mathf.Pow(1.18f, -scroll);
                    _strategyOrthographicSize = math.clamp(_strategyOrthographicSize * factor, minHv, maxHv);
                }
                // 缩放会改变可视范围，边界要重新钳一次，否则拉远后能把镜头推出场地。
                ClampStrategyFocus();
            }

            if (_strategyFollow != null)
            {
                (bool ok, float2 target) = _strategyFollow();
                if (!ok)
                {
                    StopFollow(); // 选中的机器没了 / 取消选中：停止跟随，镜头停在原处。
                }
                else
                {
                    _strategyFocus = math.lerp(_strategyFocus, target, 1f - math.exp(-DirectFollowLambda * dt));
                    ClampStrategyFocus();
                }
            }

            _camera.transform.position = BinGames.Sim.ViewOrigin.ToView(StrategyCameraPosition());
            ApplyViewSize(_strategyOrthographicSize, _strategyFocus);
        }

        private float2 ReadPanInput(out bool fromEdge)
        {
            fromEdge = false;
            float x = 0f;
            float y = 0f;
            // FG0-UX-01：平移键全部走可重绑动作（WASD 与方向键两组），不再写字面量 KeyCode。
            if (InputRouter.GetActionKey(GameActionId.MoveLeft, InputScope.Strategy) ||
                InputRouter.GetActionKey(GameActionId.StrategyPanLeft, InputScope.Strategy)) { x -= 1f; }
            if (InputRouter.GetActionKey(GameActionId.MoveRight, InputScope.Strategy) ||
                InputRouter.GetActionKey(GameActionId.StrategyPanRight, InputScope.Strategy)) { x += 1f; }
            if (InputRouter.GetActionKey(GameActionId.MoveBack, InputScope.Strategy) ||
                InputRouter.GetActionKey(GameActionId.StrategyPanDown, InputScope.Strategy)) { y -= 1f; }
            if (InputRouter.GetActionKey(GameActionId.MoveForward, InputScope.Strategy) ||
                InputRouter.GetActionKey(GameActionId.StrategyPanUp, InputScope.Strategy)) { y += 1f; }

            if (x != 0f || y != 0f)
            {
                return new float2(x, y);
            }

            // 屏幕边缘推屏。只在指针确实在窗口内时生效，否则 Alt-Tab 出去镜头会自己一直飘。
            // 设置“边缘平移”关闭时完全不推（此前该开关无人读取，边缘平移永远开着）。
            if (!(GameSettings.EdgePanEnabled || InputRouter.BuildDragActive) ||
                !InputRouter.TryGetPointer(InputScope.Strategy, out Vector3 pointer) ||
                pointer.x < 0f || pointer.y < 0f ||
                pointer.x > Screen.width || pointer.y > Screen.height)
            {
                return float2.zero;
            }

            if (pointer.x <= StrategyEdgePanMargin) { x -= 1f; }
            else if (pointer.x >= Screen.width - StrategyEdgePanMargin) { x += 1f; }
            if (pointer.y <= StrategyEdgePanMargin) { y -= 1f; }
            else if (pointer.y >= Screen.height - StrategyEdgePanMargin) { y += 1f; }
            fromEdge = x != 0f || y != 0f;
            return new float2(x, y);
        }

        private void ClampStrategyFocus()
        {
            if (_hasRectBounds)
            {
                _strategyFocus = math.clamp(_strategyFocus, _boundsMin, _boundsMax);
                return;
            }
            float limit = _arenaHalfExtent + StrategyBoundsPadding;
            _strategyFocus = math.clamp(_strategyFocus, new float2(-limit, -limit), new float2(limit, limit));
        }

        private Vector3 StrategyCameraPosition()
        {
            return CameraPositionFor(_strategyFocus);
        }

        /// <summary>镜头的世界坐标位置（写 Transform 前用 ViewOrigin.ToView 减原点）。</summary>
        private Vector3 CameraPositionFor(float2 focus)
        {
            if (TrueAltitudeZoom && GroundHeightProvider != null && _camera != null && !_camera.orthographic)
            {
                float fy = GroundHeightProvider(focus.x, focus.y);
                return new Vector3(focus.x + _followOffset.x, fy + _followOffset.y, focus.y + _followOffset.z);
            }
            return new Vector3(focus.x + _followOffset.x, _followOffset.y, focus.y + _followOffset.z);
        }

        /// <summary>S-38 PL-CAM-01：可选平滑缩放显示值钩子（默认 null，不改变 _strategyOrthographicSize 目标值语义）。</summary>
        public static System.Func<float, float, float> PlZoomSmoothHook;
        /// <summary>S-38 PL-CAM-01：可选平移惯性钩子（输入速度、有无输入、是否边缘/跟随、dt）。</summary>
        public static System.Func<float2, bool, bool, float, float2> PlPanInertiaHook;

        private void ApplyViewSize(float halfView)
        {
            ApplyViewSize(halfView, null);
        }

        private void ApplyViewSize(float halfView, float2? explicitFocus)
        {
            if (PlZoomSmoothHook != null)
            {
                float stepDt = _lastStepDt > 0f ? _lastStepDt : math.min(RealDeltaTime(), MaxStepSeconds);
                halfView = PlZoomSmoothHook(halfView, stepDt); // S-38 PL-CAM-01：统一复用钳制步长
            }
            // 半高继续作为缩放、地点记忆与震屏的统一尺度；透视相机同步换算实际视角。
            _camera.orthographicSize = halfView;
            if (!_camera.orthographic)
            {
                if (TrueAltitudeZoom)
                {
                    float2 focusXZ;
                    Vector3 focusWorld;
                    if (explicitFocus.HasValue)
                    {
                        focusXZ = explicitFocus.Value;
                        float fy = GroundHeightProvider != null ? GroundHeightProvider(focusXZ.x, focusXZ.y) : 0f;
                        focusWorld = new Vector3(focusXZ.x, fy, focusXZ.y);
                    }
                    else
                    {
                        Vector3 camWorld = BinGames.Sim.ViewOrigin.ToWorld(_camera.transform.position);
                        focusWorld = camWorld - _followOffset;
                        focusXZ = new float2(focusWorld.x, focusWorld.z);
                        if (GroundHeightProvider != null)
                        {
                            focusWorld.y = GroundHeightProvider(focusWorld.x, focusWorld.z);
                        }
                    }

                    EvaluateTrueAltitudeRig(halfView, out float dist, out float pitchDeg, out float fovDeg);
                    if (_pitchOverrideDeg.HasValue)
                    {
                        pitchDeg = _pitchOverrideDeg.Value;
                    }

                    if (PlanetCameraRigProvider != null)
                    {
                        float stepDt = _lastStepDt > 0f ? _lastStepDt : math.min(RealDeltaTime(), MaxStepSeconds);
                        if (PlanetCameraRigProvider(_camera, focusXZ, halfView, _pitchOverrideDeg, _initialYawDeg, stepDt,
                                out Vector3 viewPos, out Quaternion rigRot, out float rigFov, out float rigNear, out float rigFar))
                        {
                            Vector3 rigFwd = rigRot * Vector3.forward;
                            _followOffset = -rigFwd * dist;
                            _camera.transform.position = viewPos;
                            _camera.transform.rotation = rigRot;
                            _camera.fieldOfView = rigFov;
                            _camera.nearClipPlane = rigNear;
                            _camera.farClipPlane = rigFar;
                            return;
                        }
                    }

                    Quaternion rot = Quaternion.Euler(pitchDeg, _initialYawDeg, 0f);
                    Vector3 fwd = rot * Vector3.forward;
                    _followOffset = -fwd * dist;
                    _camera.transform.rotation = rot;
                    _camera.fieldOfView = fovDeg;
                    float minFar = MinFarClipPlane > 0f ? MinFarClipPlane : 260f;
                    _camera.farClipPlane = Mathf.Max(minFar, dist * 3.2f + 180f);
                    _camera.transform.position = BinGames.Sim.ViewOrigin.ToView(focusWorld + _followOffset);
                }
                else if (_perspectiveDistance > 0f)
                {
                    _camera.fieldOfView = 2f * Mathf.Atan(halfView / _perspectiveDistance) * Mathf.Rad2Deg;
                }
            }
        }

        /// <summary>
        /// Phase 2 全尺度真高度相机曲线：按可视地面半高平滑映射俯仰角（35°→55°→72°→82°→88°）、FOV 与真实斜距。
        /// </summary>
        public static void EvaluateTrueAltitudeRig(float halfView, out float distanceM, out float pitchDeg, out float fovDeg)
        {
            float hv = Mathf.Max(3f, halfView);
            if (hv <= 12f)
            {
                float t = Mathf.Clamp01((hv - 4f) / 8f);
                pitchDeg = Mathf.Lerp(35f, 55f, t);
                fovDeg = Mathf.Lerp(42f, 38f, t);
            }
            else if (hv <= 36f)
            {
                float t = Mathf.Clamp01((hv - 12f) / 24f);
                pitchDeg = Mathf.Lerp(55f, 72f, t);
                fovDeg = Mathf.Lerp(38f, 34f, t);
            }
            else if (hv <= 120f)
            {
                float t = Mathf.Clamp01((hv - 36f) / 84f);
                pitchDeg = Mathf.Lerp(72f, 82f, t);
                fovDeg = Mathf.Lerp(34f, 36f, t);
            }
            else if (hv <= 340f)
            {
                float t = Mathf.Clamp01((hv - 120f) / 220f);
                pitchDeg = Mathf.Lerp(82f, 88f, t);
                fovDeg = Mathf.Lerp(36f, 42f, t);
            }
            else
            {
                float t = Mathf.Clamp01((hv - 340f) / 340f);
                pitchDeg = 88f;
                fovDeg = Mathf.Lerp(42f, 45f, t);
            }

            float tanHalf = Mathf.Tan(fovDeg * 0.5f * Mathf.Deg2Rad);
            distanceM = hv / Mathf.Max(0.05f, tanHalf);
        }

        /// <summary>直控跟随目标。只认"确实有受控实体"，回退锚点不算——那是战略视角的活。</summary>
        private bool TryGetDirectAnchor(out float2 anchor)
        {
            if (_anchorProvider != null && _anchorProvider(out anchor))
            {
                return true;
            }

            anchor = float2.zero;
            return false;
        }
    }
}
