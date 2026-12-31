using System.Collections.Generic;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Feedback;
using GameLogic.Stage;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.Kit
{
    /// <summary>
    /// FG2-FW-04（FGR-FW-043“触发时弹出反应名”“大量触发时聚合显示，同一屏幕每秒弹字有上限”；承接 DEBT-FG2FW02-02“读法触发的弹字”）：
    /// 把 <see cref="ReactionPopups"/> 里的弹字画在目标头上（世界坐标投到屏幕，边飘边淡出）。
    /// - 只画，不决定：聚合、每秒上限、设置开关都在 <see cref="ReactionPopups"/>；这里固定一个标签池（reaction.popup_pool 条），每帧按存活的弹字摆位置。
    /// - 换观察地点 / 离开世界时清空（“同一屏幕”）；镜头背后的弹字不画。
    /// - 不拦截点击（整层 picking-mode = Ignore）；sortingOrder -1：所有 HUD 与面板之下，会被窗口盖住（ADR-FW-004 决策）。
    /// 每帧 O(弹字池大小)，与单位数、触发次数无关。
    /// </summary>
    public sealed class ReactionPopupHudUIToolkit : UiKitPanelHost
    {
        public const int Order = -1;

        public static ReactionPopupHudUIToolkit Instance { get; private set; }

        private VisualElement _layer;
        private readonly List<Label> _pool = new List<Label>();
        private readonly List<int> _poolSerial = new List<int>();
        private readonly List<int> _poolCount = new List<int>();
        private string _lastObserved;
        private VisualElement _static;
        private Label _staticLabel;
        private readonly List<VisualElement> _staticBars = new List<VisualElement>(6);
        private Camera _cachedCamera;

        /// <summary>FG12-EVT-03 自检读点：信号杂波层是否显示、提示文字。</summary>
        public bool StaticVisible => _static != null && !_static.ClassListContains("uk-hidden");
        public string StaticText => _staticLabel?.text ?? string.Empty;
        public float StaticBarTop(int i) => i >= 0 && i < _staticBars.Count ? _staticBars[i].style.top.value.value : -1f;

        /// <summary>自检读点：本帧画出来的弹字条数与文字。</summary>
        public int VisibleCount { get; private set; }
        public string VisibleText(int i) => i >= 0 && i < _pool.Count && i < VisibleCount ? _pool[i].text : string.Empty;

        protected override string UxmlLocation => "ReactionPopupHud";
        protected override int SortingOrder => Order;

        private void Awake()
        {
            Instance = this;
        }

        protected override void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
            base.OnDestroy();
        }

        protected override void OnReady(VisualElement root)
        {
            BindView(root);
        }

        public void BindView(VisualElement root)
        {
            Instance = this;
            _layer = root.Q<VisualElement>("ReactionPopupLayer");
            _layer.pickingMode = PickingMode.Ignore;
            _static = root.Q<VisualElement>("SignalStaticLayer");
            _staticLabel = root.Q<Label>("SignalStaticLabel");
            _staticBars.Clear();
            for (int i = 0; _static != null && root.Q<VisualElement>("SignalStaticBar" + i) is { } bar; i++)
            {
                _staticBars.Add(bar);
            }
            EnsurePool(ReactionPopups.PoolSize);
        }

        private void EnsurePool(int size)
        {
            while (_pool.Count < size)
            {
                var l = new Label { pickingMode = PickingMode.Ignore };
                l.AddToClassList("rp-popup");
                l.AddToClassList("uk-hidden");
                _layer.Add(l);
                _pool.Add(l);
                _poolSerial.Add(0);
                _poolCount.Add(0);
            }
        }

        private Camera ResolveCamera()
        {
            if (_cachedCamera != null && _cachedCamera.isActiveAndEnabled && _cachedCamera.CompareTag("MainCamera"))
            {
                return _cachedCamera;
            }
            _cachedCamera = Camera.main;
            return _cachedCamera;
        }

        private void Update()
        {
            if (_layer == null)
            {
                return;
            }
            bool inWorld = InWorldOverrideForTests || (CampaignSession.Current != null && GameRoot.AnyRegionActive);
            if (!inWorld)
            {
                if (StaticVisible || VisibleCount > 0 || DamageVisibleCount > 0
                    || ReactionPopups.Active.Count > 0 || ReactionPopups.PendingCount > 0 || DamageNumbers.Active.Count > 0)
                {
                    Tick(null, ReactionFeedback.RealTime());
                }
                return;
            }
            bool needCamera = ReactionPopups.Active.Count > 0 || ReactionPopups.PendingCount > 0 || DamageNumbers.Active.Count > 0;
            Tick(needCamera ? ResolveCamera() : null, ReactionFeedback.RealTime());
        }

        /// <summary>FG12-EVT-03（FGR-EVT-021）：信号幽灵预警中显示全屏杂波，横向噪点带每帧换位置与透明度（真实时间驱动，纯表现；暂停时照样闪，预警计时本身是游戏时间）。</summary>
        private void TickStatic(bool inWorld, float now)
        {
            if (_static == null)
            {
                return;
            }
            bool on = inWorld && GameLogic.Campaign.Env.SignalGhostService.StaticActive(CampaignSession.Current);
            if (on != StaticVisible)
            {
                _static.EnableInClassList("uk-hidden", !on);
                if (on && _staticLabel != null)
                {
                    _staticLabel.text = GameLogic.Localization.GameText.Get("signal_ghost.static");
                }
            }
            if (!on)
            {
                return;
            }
            // 设置“降低闪光”（AC-ACC-003）：噪点带固定不动。
            int frame = GameLogic.Settings.GameSettings.FlashReductionEnabled ? 0 : Time.frameCount;
            for (int i = 0; i < _staticBars.Count; i++)
            {
                uint h = (uint)(frame * 2654435761u) ^ (uint)((i + 1) * 40503u);
                h ^= h >> 13;
                h *= 0x5bd1e995u;
                _staticBars[i].style.top = Length.Percent(h % 97u);
                _staticBars[i].style.opacity = 0.25f + (h >> 24) / 340f;
            }
        }

        /// <summary>每帧（自检直接调，给定镜头与真实秒）。</summary>
        public void Tick(Camera camera, float now)
        {
            if (_layer == null)
            {
                return;
            }
            bool inWorld = CampaignSession.Current != null && GameRoot.AnyRegionActive;
            TickStatic(inWorld || InWorldOverrideForTests, now);
            string observed = FeedbackCues.ObservedSiteProvider?.Invoke();
            if (observed != _lastObserved || !inWorld && !InWorldOverrideForTests)
            {
                if (ReactionPopups.Active.Count > 0 || ReactionPopups.PendingCount > 0)
                {
                    ReactionPopups.Clear(); // “同一屏幕”：换观察地点 / 离开世界，旧地点的弹字不带过来。
                }
                DamageNumbers.Clear(); // FG15-UX-01：伤害数字同理。
                _lastObserved = observed;
            }
            ReactionPopups.Tick(now);
            EnsurePool(ReactionPopups.PoolSize);
            IReadOnlyList<ReactionPopups.Popup> active = ReactionPopups.Active;
            int shown = 0;
            float life = ReactionPopups.LifeSeconds;
            for (int i = 0; i < active.Count && shown < _pool.Count; i++)
            {
                ReactionPopups.Popup p = active[i];
                if (!TryPlace(camera, p, now, life, out Vector2 panelPos, out float alpha))
                {
                    continue;
                }
                Label l = _pool[shown];
                if (_poolSerial[shown] != p.Serial || _poolCount[shown] != p.Count)
                {
                    l.text = p.Text;
                    _poolSerial[shown] = p.Serial;
                    _poolCount[shown] = p.Count;
                    l.EnableInClassList("rp-popup-first", p.First);
                    l.EnableInClassList("rp-popup-reading", p.Reading);
                }
                // 位置 / 透明度是数据驱动的运行时数值（世界坐标投影），按 UI Toolkit 红线 2 允许直接写 style；其余外观全在 USS。
                l.style.left = panelPos.x;
                l.style.top = panelPos.y;
                l.style.opacity = alpha;
                if (l.ClassListContains("uk-hidden"))
                {
                    l.RemoveFromClassList("uk-hidden");
                }
                shown++;
            }
            for (int i = shown; i < _pool.Count; i++)
            {
                if (!_pool[i].ClassListContains("uk-hidden"))
                {
                    _pool[i].AddToClassList("uk-hidden");
                }
                _poolSerial[i] = 0;
            }
            VisibleCount = shown;
            TickDamageNumbers(camera, now);
        }

        // ── FG15-UX-01（FGR-SYS-020“伤害数字”）：与弹字同一层、独立标签池（外观 .rp-damage）──
        private readonly List<Label> _damagePool = new List<Label>();
        private readonly List<int> _damageSerial = new List<int>();
        private readonly List<float> _damageAmount = new List<float>();

        /// <summary>自检：这一帧画出了几条伤害数字。</summary>
        public int DamageVisibleCount { get; private set; }

        private void TickDamageNumbers(Camera camera, float now)
        {
            DamageNumbers.Tick(now);
            IReadOnlyList<DamageNumbers.Entry> active = DamageNumbers.Active;
            while (_damagePool.Count < active.Count)
            {
                var l = new Label { pickingMode = PickingMode.Ignore };
                l.AddToClassList("rp-damage");
                l.AddToClassList("uk-hidden");
                _layer.Add(l);
                _damagePool.Add(l);
                _damageSerial.Add(0);
                _damageAmount.Add(0f);
            }
            int shown = 0;
            float life = DamageNumbers.LifeSeconds;
            for (int i = 0; i < active.Count; i++)
            {
                DamageNumbers.Entry d = active[i];
                float age = Mathf.Max(0f, now - d.Born);
                float alpha = Mathf.Clamp01(1f - Mathf.Max(0f, now - d.LastBump - life * 0.5f) / Mathf.Max(0.01f, life * 0.5f));
                Vector2 panelPos = default;
                if (camera != null && _layer.panel != null)
                {
                    Vector3 screen = camera.WorldToScreenPoint(BinGames.Sim.ViewOrigin.ToView(d.Position + Vector3.up * Mathf.Min(1f, age * 0.8f)));
                    if (screen.z <= 0f || screen.x < -64f || screen.x > Screen.width + 64f || screen.y < -64f || screen.y > Screen.height + 64f)
                    {
                        continue;
                    }
                    panelPos = RuntimePanelUtils.ScreenToPanel(_layer.panel, new Vector2(screen.x, Screen.height - screen.y));
                }
                else if (!(camera == null && InWorldOverrideForTests))
                {
                    continue;
                }
                Label l = _damagePool[shown];
                if (_damageSerial[shown] != d.Serial || !Mathf.Approximately(_damageAmount[shown], d.Amount))
                {
                    l.text = d.Text;
                    _damageSerial[shown] = d.Serial;
                    _damageAmount[shown] = d.Amount;
                }
                l.style.left = panelPos.x;
                l.style.top = panelPos.y;
                l.style.opacity = alpha;
                if (l.ClassListContains("uk-hidden"))
                {
                    l.RemoveFromClassList("uk-hidden");
                }
                shown++;
            }
            for (int i = shown; i < _damagePool.Count; i++)
            {
                if (!_damagePool[i].ClassListContains("uk-hidden"))
                {
                    _damagePool[i].AddToClassList("uk-hidden");
                }
                _damageSerial[i] = 0;
            }
            DamageVisibleCount = shown;
        }

        /// <summary>自检：编辑模式下没有载入的地点时不清空。</summary>
        public static bool InWorldOverrideForTests;

        private bool TryPlace(Camera camera, ReactionPopups.Popup p, float now, float life, out Vector2 panelPos, out float alpha)
        {
            panelPos = default;
            alpha = 1f;
            float age = Mathf.Max(0f, now - p.Born);
            float sinceBump = Mathf.Max(0f, now - p.LastBump);
            alpha = Mathf.Clamp01(1f - Mathf.Max(0f, sinceBump - life * 0.6f) / Mathf.Max(0.01f, life * 0.4f));
            if (camera == null || _layer.panel == null)
            {
                return camera == null && InWorldOverrideForTests; // 自检没有镜头时只数条数。
            }
            Vector3 world = p.Position + Vector3.up * Mathf.Min(1.2f, age * 0.6f);
            Vector3 screen = camera.WorldToScreenPoint(BinGames.Sim.ViewOrigin.ToView(world));
            if (screen.z <= 0f || screen.x < -64f || screen.x > Screen.width + 64f || screen.y < -64f || screen.y > Screen.height + 64f)
            {
                return false;
            }
            panelPos = RuntimePanelUtils.ScreenToPanel(_layer.panel, new Vector2(screen.x, Screen.height - screen.y));
            return true;
        }
    }
}
