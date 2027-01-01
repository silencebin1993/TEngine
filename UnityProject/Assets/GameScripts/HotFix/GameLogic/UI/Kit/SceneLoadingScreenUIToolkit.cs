using System;
using System.Globalization;
using Cysharp.Threading.Tasks;
using GameLogic.Core;
using GameLogic.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.Kit
{
    /// <summary>
    /// 正式场景与切区加载进度屏（UI Toolkit 最高层级独立宿主，Order = 30250，LazyLoad = false）：
    /// - 极简科幻直角玻璃视觉（零圆角、全本地化文本键，绝无硬编码中文）；
    /// - 打开时推入 InputRouter 模态，阻断点击/热键并天然延迟开场过场演出直到加载淡出；
    /// - 进度单调递增并平滑缓动，收尾停顿后 0.25s 平滑淡出。
    /// </summary>
    public sealed class SceneLoadingScreenUIToolkit : UiKitPanelHost
    {
        public const int Order = 30250;

        public static SceneLoadingScreenUIToolkit Instance { get; private set; }
        public static bool IsShowing { get; private set; }

        protected override string UxmlLocation => "SceneLoadingScreen";
        protected override int SortingOrder => Order;
        protected override bool LazyLoad => false;

        private VisualElement _root;
        private Label _brand;
        private Label _percent;
        private Label _title;
        private VisualElement _barFill;
        private Label _stage;
        private Label _detail;

        private bool _modalPushed;
        private bool _fading;
        private float _displayedProgress;
        private float _targetProgress;
        private int _fadeEpoch;

        private bool _pendingShow;
        private string _pendingTitle;
        private string _pendingStage;
        private string _pendingDetail;
        private float _pendingProgress;

        // ── 自检与运行期只读查询 ──────────────────────────────────────────────────
        public bool PanelVisible => _root != null && !_root.ClassListContains("uk-hidden");
        public bool IsFading => _fading;
        public float DisplayedProgress => _displayedProgress;
        public float TargetProgress => _targetProgress;
        public string TitleText => _title?.text ?? string.Empty;
        public string StageText => _stage?.text ?? string.Empty;
        public string DetailText => _detail?.text ?? string.Empty;
        public string PercentText => _percent?.text ?? string.Empty;

        private void Awake()
        {
            Instance = this;
        }

        protected override void OnDestroy()
        {
            ReleaseModalIfHeld();
            if (Instance == this)
            {
                IsShowing = false;
                Instance = null;
            }
            base.OnDestroy();
        }

        protected override void OnReady(VisualElement root)
        {
            BindView(root);
            if (_pendingShow)
            {
                _pendingShow = false;
                ShowInternal(_pendingTitle, _pendingStage, _pendingDetail, _pendingProgress);
            }
        }

        public void BindView(VisualElement root)
        {
            Instance = this;
            _root = root.Q<VisualElement>("LoadingRoot");
            _brand = root.Q<Label>("LoadingBrand");
            _percent = root.Q<Label>("LoadingPercent");
            _title = root.Q<Label>("LoadingTitle");
            _barFill = root.Q<VisualElement>("LoadingBarFill");
            _stage = root.Q<Label>("LoadingStage");
            _detail = root.Q<Label>("LoadingDetail");
            if (_brand != null)
            {
                _brand.text = GameText.Get("ui.loading.brand");
            }
            ApplyVisualProgress(0f);
        }

        /// <summary>立即显示加载屏（第 1 帧立现并推入模态）。</summary>
        public static void Show(string titleText, string stageText, string detailText = null, float initialProgress = 0.02f)
        {
            if (Instance == null)
            {
                return;
            }
            if (!Instance.IsReady)
            {
                Instance.EnsureLoaded();
            }
            if (Instance._root == null)
            {
                Instance._pendingShow = true;
                Instance._pendingTitle = titleText;
                Instance._pendingStage = stageText;
                Instance._pendingDetail = detailText;
                Instance._pendingProgress = initialProgress;
                IsShowing = true;
                Instance.AcquireModalIfNeeded();
                return;
            }
            Instance.ShowInternal(titleText, stageText, detailText, initialProgress);
        }

        /// <summary>单调推进目标进度与中文阶段说明（绝不倒退）。</summary>
        public static void Report(float progress01, string stageText = null, string detailText = null)
        {
            if (Instance == null)
            {
                return;
            }
            float clamped = Mathf.Clamp01(progress01);
            if (!Instance.IsReady && Instance._pendingShow)
            {
                Instance._pendingProgress = Mathf.Max(Instance._pendingProgress, clamped);
                if (stageText != null) Instance._pendingStage = stageText;
                if (detailText != null) Instance._pendingDetail = detailText;
                return;
            }
            Instance.ReportInternal(clamped, stageText, detailText);
        }

        /// <summary>将进度推满至 100%，短暂定格后平滑淡出并释放模态。</summary>
        public static async UniTask FinishAndHideAsync(string readyStageText = null, string readyDetailText = null,
            float holdAtFullSeconds = 0.12f, float fadeSeconds = 0.25f)
        {
            if (Instance == null)
            {
                IsShowing = false;
                return;
            }
            await Instance.FinishAndHideInternalAsync(readyStageText, readyDetailText, holdAtFullSeconds, fadeSeconds);
        }

        /// <summary>立即无动画隐藏并释放模态（错误回滚 / 退出到主菜单 / 编辑模式自检）。</summary>
        public static void HideImmediate()
        {
            if (Instance == null)
            {
                IsShowing = false;
                return;
            }
            Instance.HideImmediateInternal();
        }

        private void ShowInternal(string titleText, string stageText, string detailText, float initialProgress)
        {
            _fadeEpoch++;
            _fading = false;
            _pendingShow = false;
            IsShowing = true;
            AcquireModalIfNeeded();

            if (Document != null)
            {
                Document.sortingOrder = Order;
            }
            if (_brand != null)
            {
                _brand.text = GameText.Get("ui.loading.brand");
            }
            if (_title != null)
            {
                _title.text = string.IsNullOrEmpty(titleText) ? GameText.Get("ui.loading.title.new_home") : titleText;
            }
            if (_stage != null)
            {
                _stage.text = string.IsNullOrEmpty(stageText) ? GameText.Get("ui.loading.stage.init") : stageText;
            }
            if (_detail != null)
            {
                _detail.text = detailText ?? string.Empty;
            }

            float p = Mathf.Clamp01(initialProgress);
            _displayedProgress = p;
            _targetProgress = p;
            ApplyVisualProgress(p);

            if (_root != null)
            {
                _root.style.opacity = 1f;
                _root.EnableInClassList("uk-hidden", false);
            }
        }

        private void ReportInternal(float progress01, string stageText, string detailText)
        {
            if (!IsShowing)
            {
                return;
            }
            if (progress01 > _targetProgress)
            {
                _targetProgress = progress01;
            }
            if (stageText != null && _stage != null)
            {
                _stage.text = stageText;
            }
            if (detailText != null && _detail != null)
            {
                _detail.text = detailText;
            }
            // 非 Play 模式（EditMode 自检）直接同步显示进度，不依赖 Update 驱动
            if (!Application.isPlaying)
            {
                _displayedProgress = _targetProgress;
                ApplyVisualProgress(_displayedProgress);
            }
        }

        private async UniTask FinishAndHideInternalAsync(string readyStageText, string readyDetailText,
            float holdAtFullSeconds, float fadeSeconds)
        {
            int epoch = ++_fadeEpoch;
            _pendingShow = false;
            _targetProgress = 1f;
            if (!string.IsNullOrEmpty(readyStageText) && _stage != null)
            {
                _stage.text = readyStageText;
            }
            if (readyDetailText != null && _detail != null)
            {
                _detail.text = readyDetailText;
            }

            if (!Application.isPlaying || _root == null)
            {
                _displayedProgress = 1f;
                ApplyVisualProgress(1f);
                HideImmediateInternal();
                return;
            }

            // 等待进度条平滑追到 100%（最多 0.35s，绝不拖延）
            float chaseDeadline = Time.unscaledTime + 0.35f;
            while (_displayedProgress < 0.999f && Time.unscaledTime < chaseDeadline)
            {
                if (epoch != _fadeEpoch || this == null) return;
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
            if (epoch != _fadeEpoch || this == null) return;

            _displayedProgress = 1f;
            ApplyVisualProgress(1f);

            if (holdAtFullSeconds > 0f)
            {
                float holdUntil = Time.unscaledTime + holdAtFullSeconds;
                while (Time.unscaledTime < holdUntil)
                {
                    if (epoch != _fadeEpoch || this == null) return;
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }
            }
            if (epoch != _fadeEpoch || this == null) return;

            _fading = true;
            if (fadeSeconds > 0.001f)
            {
                float start = Time.unscaledTime;
                while (true)
                {
                    if (epoch != _fadeEpoch || this == null) return;
                    float t = Mathf.Clamp01((Time.unscaledTime - start) / fadeSeconds);
                    if (_root != null)
                    {
                        _root.style.opacity = 1f - t;
                    }
                    if (t >= 1f)
                    {
                        break;
                    }
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }
            }
            if (epoch != _fadeEpoch || this == null) return;

            HideImmediateInternal();
        }

        private void HideImmediateInternal()
        {
            _fadeEpoch++;
            _pendingShow = false;
            _fading = false;
            IsShowing = false;
            if (_root != null)
            {
                _root.style.opacity = 1f;
                _root.EnableInClassList("uk-hidden", true);
            }
            ReleaseModalIfHeld();
        }

        private void Update()
        {
            if (!IsShowing || _root == null)
            {
                return;
            }
            if (_displayedProgress < _targetProgress)
            {
                float gap = _targetProgress - _displayedProgress;
                float speed = Mathf.Max(0.45f, gap * 4.5f);
                _displayedProgress = Mathf.MoveTowards(_displayedProgress, _targetProgress, Time.unscaledDeltaTime * speed);
                ApplyVisualProgress(_displayedProgress);
            }
        }

        private void ApplyVisualProgress(float progress01)
        {
            float clamped = Mathf.Clamp01(progress01);
            if (_barFill != null)
            {
                _barFill.style.width = Length.Percent(clamped * 100f);
            }
            if (_percent != null)
            {
                int pct = Mathf.Clamp(Mathf.RoundToInt(clamped * 100f), 0, 100);
                _percent.text = GameText.Format("fmt.percent", pct.ToString(CultureInfo.InvariantCulture));
            }
        }

        private void AcquireModalIfNeeded()
        {
            if (_modalPushed)
            {
                return;
            }
            _modalPushed = true;
            InputRouter.PushModal(this);
        }

        private void ReleaseModalIfHeld()
        {
            if (!_modalPushed)
            {
                return;
            }
            _modalPushed = false;
            InputRouter.PopModal(this);
        }
    }
}
