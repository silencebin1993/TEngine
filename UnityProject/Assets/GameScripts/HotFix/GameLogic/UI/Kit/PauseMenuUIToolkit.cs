using System.Collections.Generic;
using GameLogic.Campaign;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Stage;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.Kit
{
    /// <summary>
    /// FG0-UX-01（FGR-UX-001）：Esc 逐层返回的最后一层——暂停菜单。
    /// 打开：世界暂停（记下打开前是否已暂停，关闭时恢复原状）、输入上下文切到“界面”、压一层 Esc 栈；
    /// 入口：继续游戏、按键设置、通知中心、图鉴、统计、保存并返回主菜单（二次确认，写明会先保存到哪个槽位；保存失败留在游戏里并说明原因）；
    /// 开发构建另有“界面基础件样例”。
    /// </summary>
    public sealed class PauseMenuUIToolkit : UiKitPanelHost
    {
        public const int Order = 30070;

        public static PauseMenuUIToolkit Instance { get; private set; }
        public static bool IsOpen { get; private set; }
        private static bool _pendingOpen;

        private VisualElement _root;
        private Label _feedback;
        private Label _worldSeed;
        private Label _worldSettings;
        private bool _wasPausedBeforeOpen;

        protected override string UxmlLocation => "PauseMenu";
        protected override int SortingOrder => Order;
        protected override bool LazyLoad => true;

        private void Awake()
        {
            Instance = this;
        }

        public static void Open()
        {
            if (Instance == null || Instance._root == null)
            {
                _pendingOpen = true;
                Instance?.EnsureLoaded();
                return;
            }
            Instance.SetOpen(true);
        }

        public static void Close()
        {
            _pendingOpen = false;
            if (Instance != null)
            {
                Instance.ClearPendingChildParent();
                if (IsOpen || Instance.IsReady)
                {
                    Instance.SetOpen(false);
                }
            }
        }

        /// <summary>离开世界时收起：不再去改一个即将卸载的世界的暂停状态。</summary>
        public static void CloseForExit()
        {
            _pendingOpen = false;
            if (Instance != null)
            {
                Instance.ClearPendingChildParent();
                if (IsOpen)
                {
                    Instance._wasPausedBeforeOpen = true;
                    Instance.SetOpen(false);
                }
            }
        }

        protected override void OnReady(VisualElement root)
        {
            BindView(root);
            if (_pendingOpen)
            {
                _pendingOpen = false;
                SetOpen(true);
            }
        }

        public void BindView(VisualElement root)
        {
            _root = root.Q<VisualElement>("PauseMenuRoot");
            _feedback = root.Q<Label>("PauseFeedback");
            root.Q<Label>("PauseMenuTitle").text = GameText.Get("ui.pause.title");
            Bind(root, "PauseResume", "ui.pause.resume", () => SetOpen(false));
            // FG15-UX-01（FGR-SYS-020）：设置全集（与主菜单“全部设置…”同一个面板），盖在暂停菜单上面，关掉回到暂停菜单。
            SettingsButton = Bind(root, "PauseSettings", "ui.pause.settings", SettingsPanelUIToolkit.Open);
            Bind(root, "PauseKeyBindings", "ui.pause.keybinds", KeyBindingsPanelUIToolkit.Open);
            Bind(root, "PauseNotifications", "ui.pause.notifications", () =>
            {
                NotificationHudUIToolkit.OpenCenter();
            });
            // FG1-HUD-01（FGU-05）：图鉴入口——机制图鉴盖在暂停菜单上面，关掉回到暂停菜单。
            _codexButton = Bind(root, "PauseCodex", "pause.codex", () => GameLogic.Progression.MechanicCodex.Open(null, unlock: false));
            // FG15-UX-04（FGR-UX-040 / 041）：引导与帮助（总开关、重看看过的引导、重新显示全部引导）盖在暂停菜单上面，关掉回到暂停菜单。
            GuidanceButton = Bind(root, "PauseGuidance", "pause.guidance", GuidanceHelpPanelUIToolkit.Open);
            // FG9-NAR-01（FGU-38）：资料库盖在暂停菜单上面，关掉回到暂停菜单；按钮文字带未读条数（打开菜单时刷新）。
            LibraryButton = Bind(root, "PauseLibrary", "pause.library", NarrativeLibraryPanelUIToolkit.OpenFromMenu);
            // FG2-FW-05（FGU-20）：固件库入口——盖在暂停菜单上面，关掉回到暂停菜单。
            FirmwareButton = Bind(root, "PauseFirmware", "pause.firmware", FirmwareLibraryPanelUIToolkit.Open);
            // FG2-FW-04（卡片“伤害归因进入统计面板”）：统计面板盖在暂停菜单上面，关掉回到暂停菜单。
            StatsButton = Bind(root, "PauseStats", "pause.stats", StatsPanelUIToolkit.Open);
            // FG4-ECO-01：物资面板盖在暂停菜单上面，关掉回到暂停菜单。
            ItemsButton = Bind(root, "PauseItems", "pause.items", ItemsPanelUIToolkit.Open);
            // FG8-LOOT-03（FGU-35）：货舱面板（盖在暂停菜单上面，关掉回到暂停菜单）。
            CargoButton = Bind(root, "PauseCargo", "pause.cargo", CargoPanelUIToolkit.Open);
            // FG4-ECO-06（FGU-15）：常驻规则面板盖在暂停菜单上面，关掉回到暂停菜单。
            RulesButton = Bind(root, "PauseRules", "pause.rules", RulesPanelUIToolkit.Open);
            RosterButton = Bind(root, "PauseRoster", "pause.roster", RosterPanelUIToolkit.Open); // FG4-ECO-07
            // FG4-ECO-09（FGR-ECO-060“随时可以查看最近 3 份报告”）：离家报告盖在暂停菜单上面，关掉回到暂停菜单。
            AwayReportButton = Bind(root, "PauseAwayReport", "pause.away_report", AwayReportPanelUIToolkit.Open);
            // FG6-DEF-08（FG06 第 4 节“突袭历史：可以回看结算”）：突袭历史盖在暂停菜单上面，关掉回到暂停菜单。
            RaidHistoryButton = Bind(root, "PauseRaidHistory", "pause.raid_history", RaidResultPanelUIToolkit.Open);
            // FG12-EVT-01（FG10 第 10 节）：事件历史盖在暂停菜单上面，关掉回到暂停菜单；“事件频率”（FGR-EVT-006）点击在 关闭 / 少 / 标准 / 多 之间切换，立即生效、随存档。
            EventHistoryButton = Bind(root, "PauseEventHistory", "pause.event_history", EventHistoryPanelUIToolkit.Open);
            // FG14-SBX-01（FGR-SBX-003 / FG12 第 3 节）：坚守记录（统计 + 清洗历史）盖在暂停菜单上面，关掉回到暂停菜单；只在后日谈里显示。
            PostgameButton = Bind(root, "PausePostgame", "pause.postgame", PostgamePanelUIToolkit.Open);
            // FG15-SYS-04（FGR-SYS-081）：成就盖在暂停菜单上面，关掉回到暂停菜单（沙盒档里同样能看，剧情类写“沙盒存档不计入”）。
            AchievementsButton = Bind(root, "PauseAchievements", "pause.achievements", AchievementPanelUIToolkit.Open);
            // FG14-SBX-02（FG12 第 3 节“沙盒的设置在开局后可以部分修改”）：沙盒设置盖在暂停菜单上面，关掉回到暂停菜单；只在沙盒档里显示。
            SandboxButton = Bind(root, "PauseSandbox", "pause.sandbox", SandboxPanelUIToolkit.Open);
            // FG12-EVT-06（FGU-39）：流浪商队交易盖在暂停菜单上面，关掉回到暂停菜单；商队不在时面板写明它何时会来。
            CaravanButton = Bind(root, "PauseCaravan", "pause.caravan", CaravanTradePanelUIToolkit.Open);
            EventFrequencyButton = root.Q<Button>("PauseEventFrequency");
            if (EventFrequencyButton != null)
            {
                EventFrequencyButton.clicked += CycleEventFrequency;
                UiTooltip.Attach(EventFrequencyButton, () => new TooltipContent
                {
                    Title = GameText.Get("codex.event_director.title"),
                    Body = GameText.Format("pause.event_frequency_tip",
                        Campaign.Defense.DifficultyService.EventRate(CampaignSession.Current).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                        Campaign.Env.EventDirectorService.FrequencyMul(Campaign.Env.EventDirectorService.Frequency(CampaignSession.Current)).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                        Campaign.Env.EventDirectorService.MajorGapDays.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)),
                });
                SyncEventFrequency();
            }
            // FG6-DEF-09（FGR-DEF-060“游戏中途可以修改”）：难度面板盖在暂停菜单上面，关掉回到暂停菜单；悬停写出当前难度。
            DifficultyButton = Bind(root, "PauseDifficulty", "pause.difficulty", DifficultyPanelUIToolkit.Open);
            if (DifficultyButton != null)
            {
                UiTooltip.Attach(DifficultyButton, () => new TooltipContent
                {
                    Title = GameText.Get("ui.difficulty.title"),
                    Body = CampaignSession.Current != null
                        ? GameText.Format("ui.difficulty.current", Campaign.Defense.DifficultyService.Label(CampaignSession.Current))
                        : GameText.Get("ui.difficulty.no_campaign"),
                });
            }
            Bind(root, "PauseQuickSave", "ui.pause.quick_save", () => Campaign.CampaignAutoSaveService.QuickSave());
            Bind(root, "PauseQuickLoad", "ui.pause.quick_load", QuickLoadFromMenu);
            Bind(root, "PauseSaveQuit", "ui.pause.save_and_quit", AskSaveAndQuit);
            BindCamera(root);
            BindDisplay(root);
            BindNarrativeText(root);
            BindReactionFeedback(root);
            BindAutoPickup(root);
            _worldSeed = root.Q<Label>("PauseWorldSeed");
            _worldSettings = root.Q<Label>("PauseWorldSettings");
            Button copy = Bind(root, "PauseCopySeed", "ui.pause.copy_seed", CopySeed);
            if (copy != null)
            {
                UiTooltip.Attach(copy, () => new TooltipContent { Title = GameText.Get("ui.pause.copy_seed"), Body = SeedText() });
            }
            Button share = Bind(root, "PauseCopyShare", "ui.pause.copy_share", CopyShareCode);
            if (share != null)
            {
                UiTooltip.Attach(share, () => new TooltipContent
                {
                    Title = GameText.Get("ui.pause.copy_share"),
                    Body = (Campaign.WorldGen.WorldGenService.ShareCode(CampaignSession.Current) ?? string.Empty) + "\n" + GameText.Get("ui.newgame.share_hint"),
                });
            }
            Button gallery = Bind(root, "PauseGallery", "ui.pause.gallery", UiKitGalleryUIToolkit.Open);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            gallery?.RemoveFromClassList("uk-hidden");
#endif
            _root.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.target == _root)
                {
                    SetOpen(false);
                }
            });
        }

        // ── FG1-HUD-01：接入镜头设置（FG01 第 4 章“接入时镜头的缩放和跟随力度可以在设置里调”）──
        private Button _codexButton;
        private Slider _cameraZoom;
        private Slider _cameraFollow;
        private Label _cameraZoomLabel;
        private Label _cameraFollowLabel;
        private Button _cameraReset;

        public Button CodexButton => _codexButton;
        public Button StatsButton { get; private set; }
        public Button ItemsButton { get; private set; }
        public Button CargoButton { get; private set; }
        public Button RulesButton { get; private set; }
        public Button RosterButton { get; private set; }
        public Button RaidHistoryButton { get; private set; }
        public Button EventHistoryButton { get; private set; }
        public Button PostgameButton { get; private set; }
        public Button AchievementsButton { get; private set; }
        public Button SandboxButton { get; private set; }
        public Button CaravanButton { get; private set; }
        public Button EventFrequencyButton { get; private set; }

        /// <summary>FG12-EVT-01：事件频率按钮——下一档（关闭 → 少 → 标准 → 多 → 关闭）。</summary>
        public void CycleEventFrequency()
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            int next = (Campaign.Env.EventDirectorService.Frequency(state) + 1) % (Campaign.Env.EventDirectorService.FrequencyHigh + 1);
            if (Campaign.SandboxService.IsSandbox(state))
            {
                Campaign.SandboxService.TryChange(state, Campaign.SandboxService.Events, next); // FG14-SBX-02：沙盒里改事件频率同样记进沙盒修改记录
            }
            else
            {
                Campaign.Env.EventDirectorService.SetFrequency(state, next);
            }
            SyncEventFrequency();
        }

        public void SyncEventFrequency()
        {
            if (EventFrequencyButton != null)
            {
                EventFrequencyButton.text = GameText.Format("pause.event_frequency",
                    Campaign.Env.EventDirectorService.FrequencyName(Campaign.Env.EventDirectorService.Frequency(CampaignSession.Current)));
            }
        }
        public Button DifficultyButton { get; private set; }
        public Button SettingsButton { get; private set; }
        public Button FirmwareButton { get; private set; }
        public Slider CameraZoomSlider => _cameraZoom;
        public Slider CameraFollowSlider => _cameraFollow;
        public Button CameraResetButton => _cameraReset;
        public string CameraZoomLabelText => _cameraZoomLabel?.text ?? string.Empty;
        public string CameraFollowLabelText => _cameraFollowLabel?.text ?? string.Empty;

        private void BindCamera(VisualElement root)
        {
            Label title = root.Q<Label>("PauseCameraTitle");
            if (title != null)
            {
                title.text = GameText.Get("pause.camera_title");
            }
            _cameraZoomLabel = root.Q<Label>("PauseCameraZoomLabel");
            _cameraFollowLabel = root.Q<Label>("PauseCameraFollowLabel");
            _cameraZoom = root.Q<Slider>("PauseCameraZoom");
            _cameraFollow = root.Q<Slider>("PauseCameraFollow");
            if (_cameraZoom != null)
            {
                _cameraZoom.lowValue = Settings.GameSettings.UplinkCameraZoomMin;
                _cameraZoom.highValue = Settings.GameSettings.UplinkCameraZoomMax;
                _cameraZoom.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetUplinkCameraZoom(evt.newValue);
                    RefreshCameraLabels();
                });
                UiTooltip.Attach(_cameraZoom, () => new TooltipContent
                {
                    Title = GameText.Get("pause.camera_title"),
                    Body = GameText.Format("pause.camera_zoom_tip", Percent(Settings.GameSettings.UplinkCameraZoomMin), Percent(Settings.GameSettings.UplinkCameraZoomMax)),
                });
            }
            if (_cameraFollow != null)
            {
                _cameraFollow.lowValue = Settings.GameSettings.UplinkFollowMin;
                _cameraFollow.highValue = Settings.GameSettings.UplinkFollowMax;
                _cameraFollow.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetUplinkFollowStrength(evt.newValue);
                    RefreshCameraLabels();
                });
                UiTooltip.Attach(_cameraFollow, () => new TooltipContent
                {
                    Title = GameText.Get("pause.camera_title"),
                    Body = GameText.Format("pause.camera_follow_tip", Percent(Settings.GameSettings.UplinkFollowMin), Percent(Settings.GameSettings.UplinkFollowMax)),
                });
            }
            _cameraReset = Bind(root, "PauseCameraReset", "pause.camera_reset", () =>
            {
                Settings.GameSettings.ResetUplinkCamera();
                SyncCameraSliders();
            });
            SyncCameraSliders();
        }

        // ── FG7-ENV-01：画面——夜间亮度下限（FG07 FGR-ENV-003“设置里提供夜间亮度下限，保证可读性”）──
        private Slider _nightFloor;
        private Label _nightFloorLabel;

        public Slider NightFloorSlider => _nightFloor;
        public Button NightFloorResetButton { get; private set; }
        public string NightFloorLabelText => _nightFloorLabel?.text ?? string.Empty;

        private void BindDisplay(VisualElement root)
        {
            Label title = root.Q<Label>("PauseDisplayTitle");
            if (title != null)
            {
                title.text = GameText.Get("pause.display_title");
            }
            _nightFloorLabel = root.Q<Label>("PauseNightFloorLabel");
            _nightFloor = root.Q<Slider>("PauseNightFloor");
            if (_nightFloor != null)
            {
                _nightFloor.lowValue = Settings.GameSettings.NightBrightnessMin;
                _nightFloor.highValue = Settings.GameSettings.NightBrightnessMax;
                _nightFloor.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetNightBrightnessFloor(evt.newValue);
                    RefreshNightFloorLabel();
                });
                UiTooltip.Attach(_nightFloor, () => new TooltipContent
                {
                    Title = GameText.Get("pause.display_title"),
                    Body = GameText.Format("pause.night_floor_tip", Percent(Settings.GameSettings.NightBrightnessFloor),
                        Percent(Settings.GameSettings.NightBrightnessMin), Percent(Settings.GameSettings.NightBrightnessMax), Percent(Settings.GameSettings.NightBrightnessDefault)),
                });
            }
            NightFloorResetButton = Bind(root, "PauseNightFloorReset", "pause.night_floor_reset", () =>
            {
                Settings.GameSettings.ResetNightBrightnessFloor();
                SyncNightFloor();
            });
            SyncNightFloor();
            // FG7-ENV-02（FG07 第 4 节“静默夜画面压暗强度”）
            _silentDimLabel = root.Q<Label>("PauseSilentDimLabel");
            _silentDim = root.Q<Slider>("PauseSilentDim");
            if (_silentDim != null)
            {
                _silentDim.lowValue = Settings.GameSettings.SilentNightDimMin;
                _silentDim.highValue = Settings.GameSettings.SilentNightDimMax;
                _silentDim.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetSilentNightDim(evt.newValue);
                    RefreshSilentDimLabel();
                });
                UiTooltip.Attach(_silentDim, () => new TooltipContent
                {
                    Title = GameText.Get("pause.display_title"),
                    Body = GameText.Format("pause.silent_dim_tip", Percent(Settings.GameSettings.SilentNightDim),
                        Percent(Settings.GameSettings.SilentNightDimMin), Percent(Settings.GameSettings.SilentNightDimMax), Percent(Settings.GameSettings.SilentNightDimDefault)),
                });
            }
            SilentDimResetButton = Bind(root, "PauseSilentDimReset", "pause.silent_dim_reset", () =>
            {
                Settings.GameSettings.ResetSilentNightDim();
                SyncSilentDim();
            });
            SyncSilentDim();
            // FG7-ENV-03（FG07 第 4 节“天气视觉效果强度”）
            _weatherFxLabel = root.Q<Label>("PauseWeatherFxLabel");
            _weatherFx = root.Q<Slider>("PauseWeatherFx");
            if (_weatherFx != null)
            {
                _weatherFx.lowValue = Settings.GameSettings.WeatherFxMin;
                _weatherFx.highValue = Settings.GameSettings.WeatherFxMax;
                _weatherFx.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetWeatherFx(evt.newValue);
                    RefreshWeatherFxLabel();
                });
                UiTooltip.Attach(_weatherFx, () => new TooltipContent
                {
                    Title = GameText.Get("pause.display_title"),
                    Body = GameText.Format("pause.weather_fx_tip", Percent(Settings.GameSettings.WeatherFx),
                        Percent(Settings.GameSettings.WeatherFxMin), Percent(Settings.GameSettings.WeatherFxMax), Percent(Settings.GameSettings.WeatherFxDefault)),
                });
            }
            WeatherFxResetButton = Bind(root, "PauseWeatherFxReset", "pause.weather_fx_reset", () =>
            {
                Settings.GameSettings.ResetWeatherFx();
                SyncWeatherFx();
            });
            SyncWeatherFx();
        }

        private Slider _weatherFx;
        private Label _weatherFxLabel;

        // ── FG9-NAR-01：文本与字幕（FG11 第 8 节“文本显示速度、字幕大小可以设置”；FGR-UX-060 字幕大小）──
        private Slider _textSpeed;
        private Label _textSpeedLabel;
        private Slider _subtitleScale;
        private Label _subtitleScaleLabel;

        /// <summary>FG15-UX-04：暂停菜单“引导与帮助”。</summary>
        public Button GuidanceButton { get; private set; }
        public Button LibraryButton { get; private set; }
        public Slider TextSpeedSlider => _textSpeed;
        public Slider SubtitleScaleSlider => _subtitleScale;
        public Button TextResetButton { get; private set; }
        public string TextSpeedLabelText => _textSpeedLabel?.text ?? string.Empty;
        public string SubtitleScaleLabelText => _subtitleScaleLabel?.text ?? string.Empty;

        private void BindNarrativeText(VisualElement root)
        {
            Label title = root.Q<Label>("PauseTextTitle");
            if (title != null)
            {
                title.text = GameText.Get("pause.text_title");
            }
            _textSpeedLabel = root.Q<Label>("PauseTextSpeedLabel");
            _textSpeed = root.Q<Slider>("PauseTextSpeed");
            if (_textSpeed != null)
            {
                _textSpeed.lowValue = Settings.GameSettings.NarrativeTextSpeedMin;
                _textSpeed.highValue = Settings.GameSettings.NarrativeTextSpeedMax;
                _textSpeed.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetNarrativeTextSpeed(evt.newValue);
                    RefreshNarrativeTextLabels();
                });
                UiTooltip.Attach(_textSpeed, () => new TooltipContent
                {
                    Title = GameText.Get("pause.text_title"),
                    Body = GameText.Format("pause.text_speed_tip", Whole(Settings.GameSettings.NarrativeTextSpeed), Whole(Settings.GameSettings.NarrativeTextSpeedMin),
                        Whole(Settings.GameSettings.NarrativeTextSpeedMax), Whole(Settings.GameSettings.NarrativeTextSpeedDefault)),
                });
            }
            _subtitleScaleLabel = root.Q<Label>("PauseSubtitleScaleLabel");
            _subtitleScale = root.Q<Slider>("PauseSubtitleScale");
            if (_subtitleScale != null)
            {
                _subtitleScale.lowValue = Settings.GameSettings.SubtitleScaleMin;
                _subtitleScale.highValue = Settings.GameSettings.SubtitleScaleMax;
                _subtitleScale.RegisterValueChangedCallback(evt =>
                {
                    Settings.GameSettings.SetSubtitleScale(evt.newValue);
                    RefreshNarrativeTextLabels();
                });
                UiTooltip.Attach(_subtitleScale, () => new TooltipContent
                {
                    Title = GameText.Get("pause.text_title"),
                    Body = GameText.Format("pause.subtitle_scale_tip", Percent(Settings.GameSettings.SubtitleScale), Percent(Settings.GameSettings.SubtitleScaleMin),
                        Percent(Settings.GameSettings.SubtitleScaleMax), Percent(Settings.GameSettings.SubtitleScaleDefault)),
                });
            }
            TextResetButton = Bind(root, "PauseTextReset", "pause.text_reset", () =>
            {
                Settings.GameSettings.ResetNarrativeText();
                SyncNarrativeText();
            });
            SyncNarrativeText();
        }

        /// <summary>文本与字幕两个滑条、两个标签与“资料库”按钮的未读条数按当前设置 / 当前战役同步（打开菜单、恢复默认时）。</summary>
        public void SyncNarrativeText()
        {
            _textSpeed?.SetValueWithoutNotify(Settings.GameSettings.NarrativeTextSpeed);
            _subtitleScale?.SetValueWithoutNotify(Settings.GameSettings.SubtitleScale);
            RefreshNarrativeTextLabels();
            if (LibraryButton != null)
            {
                SyncLibraryButton();
            }
        }

        private void RefreshNarrativeTextLabels()
        {
            if (_textSpeedLabel != null)
            {
                _textSpeedLabel.text = Settings.GameSettings.NarrativeTextInstant
                    ? GameText.Get("pause.text_speed_instant")
                    : GameText.Format("pause.text_speed", Whole(Settings.GameSettings.NarrativeTextSpeed));
            }
            if (_subtitleScaleLabel != null)
            {
                _subtitleScaleLabel.text = GameText.Format("pause.subtitle_scale", Percent(Settings.GameSettings.SubtitleScale));
            }
        }

        private static string Whole(float v) => UnityEngine.Mathf.RoundToInt(v).ToString(System.Globalization.CultureInfo.InvariantCulture);

        public Slider WeatherFxSlider => _weatherFx;
        public Button WeatherFxResetButton { get; private set; }
        public string WeatherFxLabelText => _weatherFxLabel?.text ?? string.Empty;

        /// <summary>FG7-ENV-03：天气视觉效果滑条与标签按当前设置同步（打开菜单、恢复默认时）。</summary>
        public void SyncWeatherFx()
        {
            _weatherFx?.SetValueWithoutNotify(Settings.GameSettings.WeatherFx);
            RefreshWeatherFxLabel();
        }

        private void RefreshWeatherFxLabel()
        {
            if (_weatherFxLabel != null)
            {
                _weatherFxLabel.text = GameText.Format("pause.weather_fx", Percent(Settings.GameSettings.WeatherFx));
            }
        }

        private Slider _silentDim;
        private Label _silentDimLabel;

        public Slider SilentDimSlider => _silentDim;
        public Button SilentDimResetButton { get; private set; }
        public string SilentDimLabelText => _silentDimLabel?.text ?? string.Empty;

        /// <summary>静默夜压暗滑条与标签按当前设置同步（打开菜单、恢复默认时）。</summary>
        public void SyncSilentDim()
        {
            _silentDim?.SetValueWithoutNotify(Settings.GameSettings.SilentNightDim);
            RefreshSilentDimLabel();
        }

        private void RefreshSilentDimLabel()
        {
            if (_silentDimLabel != null)
            {
                _silentDimLabel.text = GameText.Format("pause.silent_dim", Percent(Settings.GameSettings.SilentNightDim));
            }
        }

        /// <summary>夜间亮度滑条与标签按当前设置同步（打开菜单、恢复默认时）。</summary>
        public void SyncNightFloor()
        {
            _nightFloor?.SetValueWithoutNotify(Settings.GameSettings.NightBrightnessFloor);
            RefreshNightFloorLabel();
        }

        private void RefreshNightFloorLabel()
        {
            if (_nightFloorLabel != null)
            {
                _nightFloorLabel.text = GameText.Format("pause.night_floor", Percent(Settings.GameSettings.NightBrightnessFloor));
            }
        }

        // ── FG2-FW-04：战斗反馈（FGR-FW-043“慢放和镜头推动都可以在设置里关闭”；卡片“慢放、镜头推动、弹字三个设置开关”；FGR-SYS-020 游戏性）──
        private Toggle _reactionPopups;
        private Toggle _awayAutoOpen;

        /// <summary>FG4-ECO-09：暂停菜单“离家报告”按钮与“远征回来时自动打开离家报告”开关（FGR-ECO-060“可以在设置里关闭”）。</summary>
        public Button AwayReportButton { get; private set; }
        public Toggle AwayAutoOpenToggle => _awayAutoOpen;
        /// <summary>FG8-QST-01：家园指引任务开关（自检读）。</summary>
        public Toggle HomeGuideToggle => _homeGuide;
        private Toggle _homeGuide;
        private Toggle _reactionSlowMotion;
        private Toggle _reactionNudge;

        public Toggle ReactionPopupsToggle => _reactionPopups;
        public Toggle ReactionSlowMotionToggle => _reactionSlowMotion;
        public Toggle ReactionNudgeToggle => _reactionNudge;
        public Button ReactionResetButton { get; private set; }
        public Button ReactionLogButton { get; private set; }

        private void BindReactionFeedback(VisualElement root)
        {
            Label title = root.Q<Label>("PauseReactionTitle");
            if (title != null)
            {
                title.text = GameText.Get("pause.reaction_title");
            }
            _reactionPopups = BindToggle(root, "PauseReactionPopups", "pause.reaction_popups", Settings.GameSettings.SetReactionPopupsEnabled,
                () => GameText.Format("pause.reaction_popups_tip", GameLogic.Campaign.Feedback.ReactionPopups.PerSecondCap));
            _reactionSlowMotion = BindToggle(root, "PauseReactionSlowMotion", "pause.reaction_slowmo", Settings.GameSettings.SetReactionSlowMotionEnabled,
                () => GameText.Format("pause.reaction_slowmo_tip", GameLogic.Campaign.Combat.ReactionFeedback.SlowMotionSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)));
            _reactionNudge = BindToggle(root, "PauseReactionNudge", "pause.reaction_nudge", Settings.GameSettings.SetReactionCameraNudgeEnabled,
                () => GameText.Get("pause.reaction_nudge_tip"));
            ReactionResetButton = Bind(root, "PauseReactionReset", "pause.reaction_reset", () =>
            {
                Settings.GameSettings.ResetReactionFeedback();
                SyncReactionToggles();
            });
            ReactionLogButton = Bind(root, "PauseReactionLog", "pause.reaction_log", ReactionLogPanelUIToolkit.Open);
            _awayAutoOpen = BindToggle(root, "PauseAwayAutoOpen", "pause.away_auto", Settings.GameSettings.SetAwayReportAutoOpen,
                () => InputDisplay.ExpandActionTokens(GameText.Get("away.panel.auto_open_tip")));
            _homeGuide = BindToggle(root, "PauseHomeGuide", "pause.home_guide", Settings.GameSettings.SetHomeGuideQuestsEnabled,
                () => GameText.Get("pause.home_guide_tip"));
            SyncReactionToggles();
        }

        private static Toggle BindToggle(VisualElement root, string name, string labelKey, System.Action<bool> setter, System.Func<string> tip)
        {
            Toggle t = root.Q<Toggle>(name);
            if (t == null)
            {
                return null;
            }
            t.label = GameText.Get(labelKey);
            t.RegisterValueChangedCallback(evt => setter(evt.newValue));
            UiTooltip.Attach(t, () => new TooltipContent { Title = GameText.Get(labelKey), Body = tip() });
            return t;
        }

        // ── FG8-LOOT-03：自动拾取开关（FGR-LOOT-030“按材料种类开关自动拾取”；接在已有设置段里，不另开设置入口）──
        private ScrollView _body;
        private Label _autoTitle;
        private Label _autoHint;
        private VisualElement _autoList;
        private readonly List<Toggle> _autoToggles = new List<Toggle>();
        private readonly List<string> _autoIds = new List<string>();

        public Button AutoPickupResetButton { get; private set; }
        public int AutoPickupToggleCount => _autoIds.Count;
        public Toggle AutoPickupToggle(string itemId)
        {
            int i = _autoIds.IndexOf(itemId);
            return i >= 0 ? _autoToggles[i] : null;
        }
        public string AutoPickupHintText => _autoHint?.text ?? string.Empty;

        private void BindAutoPickup(VisualElement root)
        {
            _body = root.Q<ScrollView>("PauseBody");
            _autoTitle = root.Q<Label>("PauseAutoTitle");
            _autoHint = root.Q<Label>("PauseAutoHint");
            _autoList = root.Q<VisualElement>("PauseAutoList");
            AutoPickupResetButton = Bind(root, "PauseAutoReset", "pause.auto_reset", () =>
            {
                Campaign.Economy.CargoService.ResetAutoPickup(CampaignSession.Current);
                SyncAutoPickup();
            });
            SyncAutoPickup();
        }

        /// <summary>按物品表重建 / 同步自动拾取开关（打开菜单、恢复默认时）。没有战役时开关禁用并写明原因。</summary>
        public void SyncAutoPickup()
        {
            if (_autoList == null)
            {
                return;
            }
            CampaignState s = CampaignSession.Current;
            if (_autoTitle != null)
            {
                _autoTitle.text = GameText.Get("pause.auto_title");
            }
            if (_autoHint != null)
            {
                _autoHint.text = s != null ? GameText.Get("pause.auto_hint") : GameText.Get("pause.auto_no_campaign");
            }
            IReadOnlyList<Campaign.Economy.ItemDef> items = Campaign.Economy.CargoService.AutoPickupItems();
            while (_autoToggles.Count < items.Count)
            {
                var t = new Toggle();
                t.AddToClassList("uk-toggle-row");
                int index = _autoToggles.Count;
                t.RegisterValueChangedCallback(evt =>
                {
                    if (index < _autoIds.Count)
                    {
                        Campaign.Economy.CargoService.SetAutoPickup(CampaignSession.Current, _autoIds[index], evt.newValue);
                    }
                });
                UiTooltip.Attach(t, () => new TooltipContent
                {
                    Title = t.label,
                    Body = index < _autoIds.Count
                        ? GameText.Format("pause.auto_tip", Campaign.Economy.ItemCatalog.NameOf(_autoIds[index]), Mathf.RoundToInt(Campaign.Economy.CargoService.PickupRadius))
                        : string.Empty,
                });
                _autoList.Add(t);
                _autoToggles.Add(t);
            }
            _autoIds.Clear();
            for (int i = 0; i < _autoToggles.Count; i++)
            {
                Toggle t = _autoToggles[i];
                bool shown = i < items.Count;
                t.EnableInClassList("uk-hidden", !shown);
                if (!shown)
                {
                    continue;
                }
                _autoIds.Add(items[i].Id);
                t.name = "PauseAuto_" + items[i].Id;
                t.label = GameText.Format("pause.auto_item", items[i].Name);
                t.SetValueWithoutNotify(Campaign.Economy.CargoService.IsAutoPickup(s, items[i].Id));
                t.SetEnabled(s != null);
            }
            AutoPickupResetButton?.SetEnabled(s != null);
        }

        /// <summary>货舱面板“自动拾取设置…”：滚到自动拾取段。</summary>
        public void ScrollToAutoPickup()
        {
            if (_body != null && _autoTitle != null)
            {
                _body.ScrollTo(_autoTitle);
            }
        }

        /// <summary>三个开关按当前设置同步（打开菜单、恢复默认时）。</summary>
        public void SyncReactionToggles()
        {
            _reactionPopups?.SetValueWithoutNotify(Settings.GameSettings.ReactionPopupsEnabled);
            _awayAutoOpen?.SetValueWithoutNotify(Settings.GameSettings.AwayReportAutoOpen);
            _homeGuide?.SetValueWithoutNotify(Settings.GameSettings.HomeGuideQuestsEnabled);
            _reactionSlowMotion?.SetValueWithoutNotify(Settings.GameSettings.ReactionSlowMotionEnabled);
            _reactionNudge?.SetValueWithoutNotify(Settings.GameSettings.ReactionCameraNudgeEnabled);
        }

        /// <summary>滑条与标签按当前设置同步（打开菜单、恢复默认时）。</summary>
        public void SyncCameraSliders()
        {
            _cameraZoom?.SetValueWithoutNotify(Settings.GameSettings.UplinkCameraZoom);
            _cameraFollow?.SetValueWithoutNotify(Settings.GameSettings.UplinkFollowStrength);
            RefreshCameraLabels();
        }

        private void RefreshCameraLabels()
        {
            if (_cameraZoomLabel != null)
            {
                _cameraZoomLabel.text = GameText.Format("pause.camera_zoom", Percent(Settings.GameSettings.UplinkCameraZoom));
            }
            if (_cameraFollowLabel != null)
            {
                _cameraFollowLabel.text = GameText.Format("pause.camera_follow", Percent(Settings.GameSettings.UplinkFollowStrength));
            }
        }

        private static string Percent(float v) => UnityEngine.Mathf.RoundToInt(v * 100f).ToString(System.Globalization.CultureInfo.InvariantCulture);

        private Button Bind(VisualElement root, string name, string textKey, System.Action onClick)
        {
            Button b = root.Q<Button>(name);
            if (b == null)
            {
                return null;
            }
            b.text = GameText.Get(textKey);
            b.clicked += () => UiEscapeStack.OpenChild(this, onClick);
            return b;
        }

        public void SetOpen(bool open)
        {
            if (_root == null || open == IsOpen)
            {
                return;
            }
            IsOpen = open;
            _root.EnableInClassList("uk-hidden", !open);
            if (open)
            {
                GuidanceHooks.Raise(GuidanceHooks.PauseMenuFirstOpen);
                _wasPausedBeforeOpen = GameRoot.IsWorldPaused;
                GameRoot.SetWorldPaused(true);
                InputRouter.PushModal(this);
                UiEscapeStack.Push(this, () => SetOpen(false));
                if (_feedback != null)
                {
                    _feedback.text = string.Empty;
                }
                RefreshWorldInfo();
                SyncCameraSliders();
                SyncNightFloor();
                SyncSilentDim();
                SyncWeatherFx();
                SyncNarrativeText();
                SyncReactionToggles();
                SyncAutoPickup();
                SyncEventFrequency();
                PostgameButton?.EnableInClassList("uk-hidden", !Campaign.Endgame.PostgameService.Started(CampaignSession.Current));
                SandboxButton?.EnableInClassList("uk-hidden", !Campaign.SandboxService.IsSandbox(CampaignSession.Current));
            }
            else
            {
                InputRouter.PopModal(this);
                UiEscapeStack.Remove(this);
                if (!_wasPausedBeforeOpen)
                {
                    GameRoot.SetWorldPaused(false);
                }
            }
        }

        /// <summary>种子与世界设置（FGR-GEN-001：种子显示在暂停菜单、可以一键复制；FG17 第 4 节：暂停菜单里可以查看当前世界的设置）。</summary>
        public void RefreshWorldInfo()
        {
            CampaignState state = CampaignSession.Current;
            if (_worldSeed != null)
            {
                _worldSeed.text = state?.World != null ? GameText.Format("ui.pause.world_seed", SeedText()) : string.Empty;
            }
            if (_worldSettings != null)
            {
                _worldSettings.text = Campaign.WorldGen.WorldGenService.DescribeSettings(state);
                if (Campaign.SandboxService.IsSandbox(state))
                {
                    // FG14-SBX-02（FGR-SBX-011“暂停菜单上清楚标出沙盒及其设置”）
                    _worldSettings.text += "\n" + GameText.Format("save.card.sandbox_settings", Campaign.SandboxService.Describe(Campaign.SandboxService.Code(state)));
                }
            }
        }

        public string WorldSeedLabelText => _worldSeed?.text ?? string.Empty;
        public string WorldSettingsLabelText => _worldSettings?.text ?? string.Empty;
        public string FeedbackText => _feedback?.text ?? string.Empty;

        private static string SeedText() =>
            CampaignSession.Current?.World != null
                ? CampaignSession.Current.World.WorldSeed.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;

        /// <summary>把世界种子复制到系统剪贴板（按钮与自检同一入口）。</summary>
        public void CopySeed()
        {
            string seed = SeedText();
            if (string.IsNullOrEmpty(seed))
            {
                return;
            }
            UnityEngine.GUIUtility.systemCopyBuffer = seed;
            if (_feedback != null)
            {
                _feedback.text = GameText.Format("ui.pause.seed_copied", seed);
            }
        }

        /// <summary>FG3-GEN-01（FGR-GEN-071）：把分享短码复制到系统剪贴板（按钮与自检同一入口）。原型地形的旧存档没有短码，按钮什么也不做。</summary>
        public void CopyShareCode()
        {
            string code = Campaign.WorldGen.WorldGenService.ShareCode(CampaignSession.Current);
            if (string.IsNullOrEmpty(code))
            {
                return;
            }
            UnityEngine.GUIUtility.systemCopyBuffer = code;
            if (_feedback != null)
            {
                _feedback.text = GameText.Format("ui.pause.share_copied", code);
            }
        }

        /// <summary>FG15-SYS-01：暂停菜单“快速读档”——没有快速存档时在菜单里说明；有就关菜单、收起世界并读回快速存档。</summary>
        private void QuickLoadFromMenu()
        {
            if (!Campaign.CampaignAutoSaveService.HasQuickSave())
            {
                if (_feedback != null)
                {
                    _feedback.text = GameText.Get("save.quick.none");
                }
                return;
            }
            _wasPausedBeforeOpen = true; // 马上收起世界，不要在关闭时再去改一个即将销毁的世界的暂停状态。
            SetOpen(false);
            if (Application.isPlaying)
            {
                Cysharp.Threading.Tasks.UniTaskExtensions.Forget(GameRoot.QuickLoadAsync());
            }
            else
            {
                GameRoot.QuickLoad();
            }
        }

        private void AskSaveAndQuit()
        {
            int slot = CampaignSession.ActiveSlotIndex;
            var request = new ConfirmRequest
            {
                Title = GameText.Get("ui.pause.quit_title"),
                OnConfirm = () => SaveAndQuit(slot),
            };
            request.Lines.Add(GameText.Format("ui.pause.quit_line", CampaignSlotText.SlotTitle(slot)));
            UiConfirmDialog.Show(request);
        }

        private void SaveAndQuit(int slot)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || slot < 0)
            {
                SetOpen(false);
                GameRoot.EndRun();
                return;
            }
            SaveResult result = SaveForQuit(slot);
            if (!result.Success)
            {
                if (_feedback != null)
                {
                    _feedback.text = GameText.Format("ui.pause.quit_failed", result.Message ?? string.Empty);
                }
                return;
            }
            _wasPausedBeforeOpen = true; // 马上离开区域，不要在关闭时再去改一个即将销毁的世界的暂停状态。
            SetOpen(false);
            GameRoot.EndRun();
        }

        /// <summary>“保存并返回主菜单”的存档部分（自检直接调）：先把区域实时状态写回记录，再走与自动存档同一个
        /// “导出机器记录 → 写盘”入口——不能直接 CampaignSaveService.Save，MachineRecords 只是存档前才刷新的快照，
        /// 跳过导出会把上次自动存档之后的新机器、阵亡、经历写丢。</summary>
        public static SaveResult SaveForQuit(int slot)
        {
            GameRoot.SyncActiveRegionForSave();
            return CampaignAutoSaveService.SaveWithExport(slot, SaveReason.Manual);
        }

        private void Update()
        {
            // 暂停菜单只属于游戏世界：世界没了（回主菜单、区域被卸载）就收起，不带着暂停与模态残留盖在主菜单上。
            if (IsOpen && !(CampaignSession.Current != null && GameRoot.AnyRegionActive))
            {
                _wasPausedBeforeOpen = true;
                SetOpen(false);
                return;
            }
            // FG9-NAR-01 审查修复（B05 状态可见）：从暂停菜单进资料库读过 / 全部标为已读后回来，“资料库（N 条未读）”跟着资料库版本号刷新（O(1) 比较，变了才重算）。
            if (IsOpen && LibraryButton != null && _narrativeRevSeen != Narrative.NarrativeService.Revision)
            {
                SyncLibraryButton();
            }
        }

        private int _narrativeRevSeen = -1;

        private void SyncLibraryButton()
        {
            _narrativeRevSeen = Narrative.NarrativeService.Revision;
            int unread = Narrative.NarrativeService.UnreadCount(CampaignSession.Current);
            LibraryButton.text = unread > 0 ? GameText.Format("pause.library_unread", unread) : GameText.Get("pause.library");
        }

        protected override void OnDestroy()
        {
            if (IsOpen)
            {
                SetOpen(false);
            }
            if (Instance == this)
            {
                Instance = null;
            }
            base.OnDestroy();
        }
    }
}
