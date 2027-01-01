using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using GameLogic.Campaign;
using GameLogic.Core;
using GameLogic.Settings;
using GameLogic.Localization;
using Log = TEngine.Log;

namespace GameLogic
{
    /// <summary>ER1-SAVE-01 骨架 + ER2-BOOT-01 战役入口收尾：《地球归还》正式主菜单——
    /// 新建/继续/读取/设置/退出五个入口 + 存档卡四态（空槽/正常/坏档/版本不兼容）。
    /// 走 TEngine UIWindow 规范；完整机械美术主题由 ER2-THEME-01 接手打磨，本类不做视觉终稿。
    ///
    /// 冷启动第一屏由 <c>GameApp.StartGameLogic</c> 直接 <c>ShowUIAsync&lt;MainMenuUI&gt;()</c> 打开
    /// （见该方法注释），归还谷地/细胞阶段自然结束后 <see cref="GameLogic.Stage.GameRoot"/> 也会
    /// 重新打开本窗口，"返回菜单"因此复用同一入口。
    ///
    /// ER2-SCENE-01 起：新建/继续/读取成功后，把结果写入 <see cref="CampaignSession"/> 后关闭主菜单
    /// 并调用 <see cref="GameLogic.Stage.GameRoot.StartHomeValley()"/>/
    /// <see cref="GameLogic.Stage.GameRoot.ResumeHomeValley()"/> 进入归还谷地正式场景
    /// （<see cref="GameLogic.Campaign.Regions.HomeValleyController"/>）。</summary>
    [Window(UILayer.UI, location: "MainMenuUI")]
    public class MainMenuUI : UIWindow
    {
        private enum MenuView
        {
            Root,
            SlotList,
            ConfirmOverwrite,
            Settings,
            /// <summary>FG3-GEN-01：新游戏设置面板（UI Toolkit）盖在上面时，uGUI 菜单全部收起（不让点击穿透到下面的按钮）。</summary>
            NewGameSetup,
        }

        #region 脚本工具生成的代码

        private Transform _tfRoot;
        private Button _btnNew;
        /// <summary>FG14-SBX-02（FGR-SBX-010）：主菜单“沙盒模式”（复制“新建”按钮，排在它后面）。</summary>
        private Button _btnSandbox;
        private Button _btnAchievements;
        /// <summary>待确认的覆盖新建是不是沙盒：只由 <see cref="ConfirmNewInSlot"/> 写入、确认 / 取消都清掉（“读取”页的空槽 / 坏档新建一律是剧情档）。</summary>
        private bool _pendingSandbox;
        private Button _btnContinue;
        private Text _textContinueReason;
        private Button _btnLoad;
        private Button _btnSettings;
        private Button _btnQuit;

        private Transform _tfSettings;
        private Button _btnSettingsBack;
        private Button _btnResetAllDefaults;

        /// <summary>ER2-INPUT-01：可重绑动作 → 按钮文字。顺序即 UI 顺序，也是
        /// <see cref="InputBindingSet.RebindableActions"/> 在设置面板里展示的全部动作。</summary>
        private readonly Dictionary<GameActionId, Text> _rebindLabels = new Dictionary<GameActionId, Text>();
        private static readonly (GameActionId Action, string RowLabel)[] RebindRows =
        {
            (GameActionId.Interact, GameText.Get("mainmenu.world_interact")),
            (GameActionId.CycleControlTarget, GameText.Get("input.action.cycle_control_target.name")), // FG1-HUD-01（FG-GAP-011）：行名运行时取动作表文本键，这里只是代码里的注记名
            (GameActionId.ToggleCameraView, GameText.Get("mainmenu.link_unlink")),
            (GameActionId.TogglePause, GameText.Get("mainmenu.pause_resume")),
            (GameActionId.Cancel, GameText.Get("mainmenu.cancel_back")),
            (GameActionId.ToggleMissionLog, GameText.Get("mainmenu.mission_log_map")),
            // FG0-UX-01：原“冲刺”行（DirectSkillSlot0）在 0.2 是尚未开放的“接入技能 1”，换成已接入玩法的“通知中心”。
            (GameActionId.ToggleNotificationCenter, GameText.Get("input.action.toggle_notification_center.name")),
        };

        private Toggle _toggleEdgePan;
        private Toggle _toggleScreenShake;
        private Toggle _toggleFlashReduction;
        private Toggle _toggleSubtitles;
        private Toggle _toggleColorblindIcons;

        private Slider _sliderUiScale;
        private Slider _sliderCameraSpeed;
        private Slider _sliderMasterVolume;
        private Slider _sliderMusicVolume;
        private Slider _sliderSfxVolume;
        private Slider _sliderUiVolume;

        /// <summary>正在等待玩家按下新键的动作；null＝当前没有在监听重绑。</summary>
        private GameActionId? _rebindListening;
        /// <summary>FG0-UX-01：改键采集（组合键、单独修饰键、滚轮、鼠标键；Esc 取消）。与 UI Toolkit 按键面板共用同一实现。</summary>
        private readonly InputCapture _rebindCapture = new InputCapture();

        /// <summary>FG0-UX-01：设置页上“全部按键设置…”按钮（运行时从“恢复默认”按钮复制一个，放在它后面，由同一个布局组排版）。
        /// 打开 UI Toolkit 的完整按键面板（全部动作、按上下文分页、搜索、冲突确认）。</summary>
        private Button _btnAllKeyBindings;
        /// <summary>FG15-UX-01：设置页上“全部设置…”（运行时复制，同“全部按键…”的做法）。</summary>
        private Button _btnAllSettings;

        private Transform _tfSlotList;
        private Text[] _slotInfoTexts;
        private Button[] _slotActionButtons;
        private Text[] _slotActionLabels;
        private Button _btnBack;

        private Transform _tfConfirmOverwrite;
        private Text _textConfirmInfo;
        private Button _btnConfirmYes;
        private Button _btnConfirmNo;
        private bool _visualSystemApplied;

        protected override void ScriptGenerator()
        {
            _tfRoot = FindChild("m_tf_Root");
            _btnNew = FindChildComponent<Button>("m_tf_Root/m_btn_New");
            _btnContinue = FindChildComponent<Button>("m_tf_Root/m_btn_Continue");
            _textContinueReason = FindChildComponent<Text>("m_tf_Root/m_text_ContinueReason");
            _btnLoad = FindChildComponent<Button>("m_tf_Root/m_btn_Load");
            _btnSettings = FindChildComponent<Button>("m_tf_Root/m_btn_Settings");
            _btnQuit = FindChildComponent<Button>("m_tf_Root/m_btn_Quit");
            _btnNew.onClick.AddListener(OnNewClicked);
            _btnSandbox = CreateSandboxButton(_btnNew);
            _btnSandbox?.onClick.AddListener(OnSandboxClicked);
            _btnContinue.onClick.AddListener(OnContinueClicked);
            _btnLoad.onClick.AddListener(OnLoadClicked);
            _btnSettings.onClick.AddListener(OnSettingsClicked);
            // FG15-SYS-04（FGR-SYS-081）：“设置”后面复制出“成就”（同一布局组排版，文字走文本键）。PlaySmokeTest 主菜单一步断言它存在、可点、能打开面板（暂停菜单入口由 FgAchievementSelfCheck K3 断言）。
            _btnAchievements = CreateCopiedButton(_btnSettings, "m_btn_Achievements", "achievement.menu.button", 1);
            _btnAchievements?.onClick.AddListener(UI.Kit.AchievementPanelUIToolkit.Open);
            _btnQuit.onClick.AddListener(OnQuitClicked);

            _tfSettings = FindChild("m_tf_Settings");
            _btnSettingsBack = FindChildComponent<Button>("m_tf_Settings/m_btn_SettingsBack");
            _btnSettingsBack.onClick.AddListener(OnSettingsBackClicked);
            _btnResetAllDefaults = FindChildComponent<Button>("m_tf_Settings/m_btn_ResetAllDefaults");
            _btnResetAllDefaults.onClick.AddListener(OnResetAllDefaultsClicked);
            _btnAllKeyBindings = CreateAllKeyBindingsButton(_btnResetAllDefaults);
            _btnAllKeyBindings?.onClick.AddListener(OnAllKeyBindingsClicked);
            // FG15-UX-01（FGR-SYS-020；“主菜单与游戏内设置保持一致”）：“全部设置…”打开与游戏内暂停菜单“设置…”同一个 UI Toolkit 面板（同一份 SettingsCatalog）。
            _btnAllSettings = CreateCopiedButton(_btnResetAllDefaults, "m_btn_AllSettings", "settings.open_all", 2);
            _btnAllSettings?.onClick.AddListener(OnAllSettingsClicked);

            // ER2-INPUT-01 附带修复：ScrollRect 补了真正的 Viewport（RectMask2D）后，Content
            // (m_tf_SettingsColumns) 多套了一层 "Viewport" 节点，这里的路径常量必须跟着改，
            // 否则 FindChildComponent 全部找空，ScriptGenerator 会在这里 NullReferenceException
            // （2026-09-21 实锤过一次：加 Viewport 时漏改了这两个路径常量）。
            const string colLeft = "m_tf_Settings/m_scroll_Settings/Viewport/m_tf_SettingsColumns/m_tf_SettingsColLeft";
            const string colRight = "m_tf_Settings/m_scroll_Settings/Viewport/m_tf_SettingsColumns/m_tf_SettingsColRight";
            foreach ((GameActionId action, string _) in RebindRows)
            {
                Button btn = FindChildComponent<Button>(colLeft + "/m_row_Rebind_" + action + "/m_btn_Rebind_" + action);
                if (btn == null)
                {
                    // 2026-09-25 实锤：代码里新增了重绑行、预制体没加对应节点，这里空引用让整个主菜单初始化中断
                    // （后面的开关/滑条/存档槽全没绑上，新建进不了游戏）。缺一行只影响这一行，不能拖垮整页；
                    // 自检 MainMenuSelfCheck 会因为缺行直接失败。
                    Log.Error($"[MainMenuUI] 预制体缺少重绑行 m_row_Rebind_{action}，该动作暂时无法在设置里重绑。");
                    continue;
                }
                _rebindLabels[action] = btn.GetComponentInChildren<Text>();
                // FG0-UX-01：行名跟动作登记表同一个名字（文本键，随语言切换），不再用预制体里写死的中文。
                foreach (Text rowText in btn.transform.parent.GetComponentsInChildren<Text>(true))
                {
                    if (!rowText.transform.IsChildOf(btn.transform) && InputActionCatalog.TryGet(action, out InputActionDef rowDef))
                    {
                        rowText.text = rowDef.DisplayName;
                        _staticTexts.Add((rowText, rowDef.NameKey));
                    }
                }
                GameActionId captured = action; // 闭包捕获，避免 foreach 变量复用坑。
                btn.onClick.AddListener(() => OnRebindButtonClicked(captured));
            }

            _toggleEdgePan = FindChildComponent<Toggle>(colLeft + "/m_row_Toggle_EdgePan/m_toggle_EdgePan");
            _toggleScreenShake = FindChildComponent<Toggle>(colLeft + "/m_row_Toggle_ScreenShake/m_toggle_ScreenShake");
            _toggleFlashReduction = FindChildComponent<Toggle>(colRight + "/m_row_Toggle_FlashReduction/m_toggle_FlashReduction");
            _toggleSubtitles = FindChildComponent<Toggle>(colRight + "/m_row_Toggle_Subtitles/m_toggle_Subtitles");
            _toggleColorblindIcons = FindChildComponent<Toggle>(colRight + "/m_row_Toggle_ColorblindIcons/m_toggle_ColorblindIcons");
            _toggleEdgePan.onValueChanged.AddListener(GameSettings.SetEdgePanEnabled);
            _toggleScreenShake.onValueChanged.AddListener(GameSettings.SetScreenShakeEnabled);
            _toggleFlashReduction.onValueChanged.AddListener(GameSettings.SetFlashReductionEnabled);
            _toggleSubtitles.onValueChanged.AddListener(GameSettings.SetSubtitlesEnabled);
            _toggleColorblindIcons.onValueChanged.AddListener(GameSettings.SetColorblindSafeIconsEnabled);

            _sliderUiScale = FindChildComponent<Slider>(colRight + "/m_row_Slider_UiScale/m_slider_UiScale");
            _sliderCameraSpeed = FindChildComponent<Slider>(colRight + "/m_row_Slider_CameraSpeed/m_slider_CameraSpeed");
            _sliderMasterVolume = FindChildComponent<Slider>(colRight + "/m_row_Slider_MasterVolume/m_slider_MasterVolume");
            _sliderMusicVolume = FindChildComponent<Slider>(colRight + "/m_row_Slider_MusicVolume/m_slider_MusicVolume");
            _sliderSfxVolume = FindChildComponent<Slider>(colRight + "/m_row_Slider_SfxVolume/m_slider_SfxVolume");
            _sliderUiVolume = FindChildComponent<Slider>(colRight + "/m_row_Slider_UiVolume/m_slider_UiVolume");
            // FG0-UX-01（FGR-UX-060）：UI 缩放范围 80%～150% 来自 fg.TbUiTuning，不信预制体里写的滑条上下限。
            _sliderUiScale.minValue = GameSettings.UiScaleMin;
            _sliderUiScale.maxValue = GameSettings.UiScaleMax;
            _sliderUiScale.onValueChanged.AddListener(GameSettings.SetUiScale);
            _sliderCameraSpeed.onValueChanged.AddListener(GameSettings.SetCameraSpeedMultiplier);
            _sliderMasterVolume.onValueChanged.AddListener(GameSettings.SetMasterVolume);
            _sliderMusicVolume.onValueChanged.AddListener(GameSettings.SetMusicVolume);
            _sliderSfxVolume.onValueChanged.AddListener(GameSettings.SetSfxVolume);
            _sliderUiVolume.onValueChanged.AddListener(GameSettings.SetUiVolume);

            _tfSlotList = FindChild("m_tf_SlotList");
            _slotInfoTexts = new[]
            {
                FindChildComponent<Text>("m_tf_SlotList/m_tf_Slot0/m_text_Slot0Info"),
                FindChildComponent<Text>("m_tf_SlotList/m_tf_Slot1/m_text_Slot1Info"),
                FindChildComponent<Text>("m_tf_SlotList/m_tf_Slot2/m_text_Slot2Info"),
            };
            _slotActionButtons = new[]
            {
                FindChildComponent<Button>("m_tf_SlotList/m_tf_Slot0/m_btn_Slot0Action"),
                FindChildComponent<Button>("m_tf_SlotList/m_tf_Slot1/m_btn_Slot1Action"),
                FindChildComponent<Button>("m_tf_SlotList/m_tf_Slot2/m_btn_Slot2Action"),
            };
            _slotActionLabels = new[]
            {
                FindChildComponent<Text>("m_tf_SlotList/m_tf_Slot0/m_btn_Slot0Action/m_text_Slot0ActionLabel"),
                FindChildComponent<Text>("m_tf_SlotList/m_tf_Slot1/m_btn_Slot1Action/m_text_Slot1ActionLabel"),
                FindChildComponent<Text>("m_tf_SlotList/m_tf_Slot2/m_btn_Slot2Action/m_text_Slot2ActionLabel"),
            };
            _btnBack = FindChildComponent<Button>("m_tf_SlotList/m_btn_Back");
            // FG15-SYS-01（FGR-SYS-001“手动存档槽不限数量（列表分页）”）：三张卡显示当前页的三个槽位，按钮点的是这一页上的槽位号。
            _slotActionButtons[0].onClick.AddListener(() => OnSlotActionClicked(PageSlotAt(0)));
            _slotActionButtons[1].onClick.AddListener(() => OnSlotActionClicked(PageSlotAt(1)));
            _slotActionButtons[2].onClick.AddListener(() => OnSlotActionClicked(PageSlotAt(2)));
            _btnBack.onClick.AddListener(OnBackClicked);
            BuildPagingAndManage();

            _tfConfirmOverwrite = FindChild("m_tf_ConfirmOverwrite");
            _textConfirmInfo = FindChildComponent<Text>("m_tf_ConfirmOverwrite/m_text_ConfirmInfo");
            _btnConfirmYes = FindChildComponent<Button>("m_tf_ConfirmOverwrite/m_btn_ConfirmYes");
            _btnConfirmNo = FindChildComponent<Button>("m_tf_ConfirmOverwrite/m_btn_ConfirmNo");
            _btnConfirmYes.onClick.AddListener(OnConfirmYesClicked);
            _btnConfirmNo.onClick.AddListener(OnConfirmNoClicked);
            TrackStaticTexts();
        }

        /// <summary>FG15-UX-03：随语言重设的静态文字（预制体写死的按钮 / 标签 / 分组标题、复制出来的按钮、重绑行名、页眉）→ 文本键。</summary>
        private readonly List<(Text Label, string Key)> _staticTexts = new List<(Text, string)>();
        private GameLanguage _staticTextsLanguage = (GameLanguage)(-1);

        /// <summary>
        /// 预制体里的中文原文按 <c>mainmenu.prefab.*</c> 键的简体中文文本认出对应键（键表在 fgdata_l10n.py；loc_scan 扫预制体，新增中文文字必须补键）。
        /// 代码会改写的动态文字（存档卡片、继续原因、覆盖说明、重绑按钮上的键名）不登记。
        /// </summary>
        private void TrackStaticTexts()
        {
            var byZh = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string k in GameText.AllKeys())
            {
                if (k.StartsWith("mainmenu.prefab.", StringComparison.Ordinal) && GameText.TryGet(k, GameLanguage.ZhCn, out string zh) && !byZh.ContainsKey(zh))
                {
                    byZh[zh] = k;
                }
            }
            var dynamic = new HashSet<Text>(_slotInfoTexts.Concat(_slotActionLabels).Concat(_rebindLabels.Values)) { _textContinueReason, _textConfirmInfo };
            foreach (Text t in _tfRoot.parent.GetComponentsInChildren<Text>(true))
            {
                if (!dynamic.Contains(t) && byZh.TryGetValue(t.text ?? string.Empty, out string key))
                {
                    _staticTexts.Add((t, key));
                }
            }
            TrackLabel(_btnSandbox, "sandbox.menu.button");
            TrackLabel(_btnAchievements, "achievement.menu.button");
            TrackLabel(_btnAllKeyBindings, "ui.keybind.open_all");
            TrackLabel(_btnAllSettings, "settings.open_all");
        }

        private void TrackLabel(Button button, string key)
        {
            Text label = button != null ? button.GetComponentInChildren<Text>(true) : null;
            if (label != null)
            {
                _staticTexts.Add((label, key));
            }
        }

        private void TrackHeader(Transform view, string name, string titleKey, string subtitleKey)
        {
            Transform header = view != null ? view.Find(name) : null;
            Text title = header != null ? header.Find("Title")?.GetComponent<Text>() : null;
            Text subtitle = header != null ? header.Find("Subtitle")?.GetComponent<Text>() : null;
            if (title != null)
            {
                _staticTexts.Add((title, titleKey));
            }
            if (subtitle != null && subtitleKey != null)
            {
                _staticTexts.Add((subtitle, subtitleKey));
            }
        }

        /// <summary>语言变了就重设全部静态文字（O(静态文字数)，只在切换那一帧）。MainMenuSelfCheck 断言切英文后主菜单无中文。</summary>
        private void ApplyStaticTexts()
        {
            if (_staticTextsLanguage == GameText.Language)
            {
                return;
            }
            _staticTextsLanguage = GameText.Language;
            foreach ((Text label, string key) in _staticTexts)
            {
                if (label != null)
                {
                    label.text = GameText.Get(key);
                }
            }
        }

        #endregion

        /// <summary>覆盖写确认目标槽位；仅在"新建"遇到三槽全满时使用。-1 表示当前没有待确认的覆盖。</summary>
        private int _pendingOverwriteSlot = -1;
        /// <summary>覆盖确认框取消后回到哪一页（从存档列表点"新建于此槽"时回列表，从主菜单"新建"时回主菜单）。</summary>
        private MenuView _confirmReturnView = MenuView.Root;

        /// <summary>S-43 PL-MENU-01：PL 主菜单 3D 背景小景接管时将 MenuBackdrop 置透明（默认 false）。</summary>
        public static bool PlDioramaTransparentBackdrop;

        protected override void OnCreate()
        {
            if (BinGames.Presentation.PresentationFeatureRegistry.IsOn(BinGames.Presentation.PresentationFeatureRegistry.MenuDioramaId))
                View.Presentation.MenuDiorama.NotifyOpened(); // S-43 PL-MENU-01
            ApplyVisualSystem();
            TrackHeader(_tfRoot, "VisualMenuHeader", "mainmenu.earth_reclamation", null);
            TrackHeader(_tfSlotList, "VisualSlotHeader", "mainmenu.campaign_files", "mainmenu.pick_a_file_to");
            TrackHeader(_tfConfirmOverwrite, "VisualConfirmHeader", "mainmenu.confirm_overwrite", "mainmenu.this_cannot_be_undone");
            ApplyStaticTexts();
            AttachClickSounds();
            SetView(MenuView.Root);
            Campaign.Platform.AchievementService.SyncPending(); // FG15-SYS-04：离线时解锁的成就在联网后补推（打开主菜单时试一次，平时每 10 秒）
            SyncCloudSaves(); // FG15-SYS-01：每次打开主菜单对账一次（冲突窗口关掉不选 = 两份原样留着，下次打开主菜单再问）
            Diagnostics.LocalPlayStats.EndSession(); // FG-GAP-047：回到主菜单 = 这一局的本地统计写盘
            Diagnostics.CrashReporter.OfferFeedbackPackAfterCrash(); // FG15-SYS-03（FGR-SYS-060）：上次没有正常退出就问一次是否生成反馈包
        }

        /// <summary>FG14-SBX-02：在“新建”后面复制出“沙盒模式”（同属根菜单的布局组，排版由布局组负责；文字走文本键）。MainMenuSelfCheck 断言它存在、可点。</summary>
        private static Button CreateSandboxButton(Button template)
        {
            if (template == null)
            {
                return null;
            }
            GameObject copy = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent, false);
            copy.name = "m_btn_Sandbox";
            copy.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + 1);
            Button button = copy.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            Text label = copy.GetComponentInChildren<Text>(true);
            if (label != null)
            {
                label.text = Localization.GameText.Get("sandbox.menu.button");
            }
            return button;
        }

        /// <summary>FG0-UX-01：在“恢复默认”按钮后面复制出“全部按键设置…”。两者同属设置页的布局组，排版由布局组负责，
        /// 不写坐标；文字走文本键。预制体没有这个节点（GameRes 子仓的预制体只能在编辑器里安全改，
        /// 这里复制既有按钮避免手改 YAML），MainMenuSelfCheck 断言它存在、可点、能打开面板。</summary>
        private static Button CreateAllKeyBindingsButton(Button template)
        {
            if (template == null)
            {
                return null;
            }
            GameObject copy = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent, false);
            copy.name = "m_btn_AllKeyBindings";
            copy.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + 1);
            Button button = copy.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            Text label = copy.GetComponentInChildren<Text>(true);
            if (label != null)
            {
                label.text = Localization.GameText.Get("ui.keybind.open_all");
            }
            return button;
        }

        /// <summary>FG15-UX-01：复制模板按钮放到它后面第 <paramref name="offset"/> 个位置（同一个布局组排版，文字走文本键）。</summary>
        private static Button CreateCopiedButton(Button template, string name, string textKey, int offset)
        {
            if (template == null)
            {
                return null;
            }
            GameObject copy = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent, false);
            copy.name = name;
            copy.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + offset);
            Button button = copy.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            Text label = copy.GetComponentInChildren<Text>(true);
            if (label != null)
            {
                label.text = Localization.GameText.Get(textKey);
            }
            return button;
        }

        private void OnAllSettingsClicked()
        {
            CancelRebindState();
            UI.Kit.SettingsPanelUIToolkit.Open();
        }

        /// <summary>ER8（DEBT-ER2BOOT01-04 音效部分）：主菜单与设置页此前按任何按钮都没有声音。UI Toolkit 面板的
        /// 点击音挂在共享面板根上（<c>FeedbackCaptionHudUIToolkit</c>），uGUI 菜单不在那个面板里，这里给窗口内
        /// 每个按钮补一次（菜单按钮都在预制体里，运行时不新建按钮）。</summary>
        private void AttachClickSounds()
        {
            AttachClickSounds(gameObject);
        }

        /// <summary>给 <paramref name="root"/> 下每个按钮挂点击音，返回挂了几个（自检直接对预制体调用）。</summary>
        public static int AttachClickSounds(GameObject root)
        {
            if (root == null)
            {
                return 0;
            }
            Button[] buttons = root.GetComponentsInChildren<Button>(true);
            foreach (Button button in buttons)
            {
                button.onClick.AddListener(PlayClickSound);
            }
            return buttons.Length;
        }

        private static void PlayClickSound() => Campaign.Feedback.FeedbackCues.Raise(Campaign.Feedback.FeedbackCueId.UiClick);

        protected override void OnRefresh()
        {
            ApplyVisualSystem();
            SetView(MenuView.Root);
        }

        // 正式菜单保留既有节点与所有业务绑定，只在运行时统一整理视觉层级。
        // 这样存档、重绑、无障碍和音量设置的功能不依赖预制体美术改动，也不会因改名失联。
        private void ApplyVisualSystem()
        {
            if (_visualSystemApplied)
            {
                return;
            }

            _visualSystemApplied = true;

            Color page = new Color(0.025f, 0.055f, 0.075f, 1f);
            Color surface = new Color(0.055f, 0.12f, 0.15f, 0.96f);
            Color raised = new Color(0.075f, 0.17f, 0.20f, 0.98f);
            Color edge = new Color(0.20f, 0.64f, 0.62f, 0.42f);
            Color text = new Color(0.88f, 0.96f, 0.95f, 1f);
            Color muted = new Color(0.55f, 0.70f, 0.71f, 1f);
            Color accent = new Color(0.25f, 0.88f, 0.76f, 1f);
            Color warning = new Color(0.96f, 0.61f, 0.29f, 1f);
            Color danger = new Color(0.90f, 0.31f, 0.31f, 1f);

            RectTransform canvasRoot = _tfRoot.parent as RectTransform;
            if (canvasRoot != null)
            {
                ConfigureMenuCanvas(canvasRoot);
                Color backdrop = PlDioramaTransparentBackdrop ? new Color(page.r, page.g, page.b, 0f) : page; // S-43 PL-MENU-01
                EnsureSurface(canvasRoot, "MenuBackdrop", backdrop, Color.clear, 0, true);
            }

            ConfigureView(_tfRoot as RectTransform, new Vector2(560f, 620f), surface, edge, 34); // FG14-SBX-02：多一个“沙盒模式”按钮（46 + 间距 12）
            ConfigureView(_tfSlotList as RectTransform, new Vector2(1120f, 720f), surface, edge, 34);
            ConfigureView(_tfConfirmOverwrite as RectTransform, new Vector2(620f, 460f), raised, new Color(warning.r, warning.g, warning.b, 0.76f), 30);
            ConfigureView(_tfSettings as RectTransform, new Vector2(1320f, 790f), surface, edge, 30);
            FitViewsToCanvas(force: true);

            Font menuFont = _textContinueReason.font;
            EnsureViewHeader(_tfRoot, "VisualMenuHeader", GameText.Get("mainmenu.earth_reclamation"), "EARTH RECLAMATION  ·  CAMPAIGN COMMAND", menuFont, accent);
            EnsureViewHeader(_tfSlotList, "VisualSlotHeader", GameText.Get("mainmenu.campaign_files"), GameText.Get("mainmenu.pick_a_file_to"), menuFont, accent);
            EnsureViewHeader(_tfConfirmOverwrite, "VisualConfirmHeader", GameText.Get("mainmenu.confirm_overwrite"), GameText.Get("mainmenu.this_cannot_be_undone"), menuFont, warning);

            ConfigureMainActions(accent, text, muted, warning, danger);
            ConfigureSaveCards(text, muted, accent, warning);
            ConfigureSettings(text, muted, accent, edge, raised);
            ConfigureTypography(text, muted, accent, warning);

            Canvas.ForceUpdateCanvases();
            RebuildLayout(_tfRoot as RectTransform);
            RebuildLayout(_tfSlotList as RectTransform);
            RebuildLayout(_tfConfirmOverwrite as RectTransform);
            RebuildLayout(_tfSettings as RectTransform);
        }

        // ER8-CONTENT-01 AC-UI-004：四个视图的设计尺寸（1920×1080 参考坐标）。UI 缩放 140% 时根画布只剩约
        // 1371×771（5:4 屏幕更窄），固定尺寸会越出屏幕——实际尺寸取“设计尺寸”与“画布减边距”的较小值，
        // 设置页主体本来就在滚动视图里，变矮不丢内容。
        private readonly Dictionary<RectTransform, Vector2> _viewDesignSizes = new Dictionary<RectTransform, Vector2>(4);
        private Vector2 _fittedCanvasSize;
        private const float ViewScreenMargin = 24f;

        private void ConfigureView(RectTransform view, Vector2 size, Color fill, Color edge, int padding)
        {
            if (view == null)
            {
                return;
            }

            _viewDesignSizes[view] = size;
            view.anchorMin = new Vector2(0.5f, 0.5f);
            view.anchorMax = new Vector2(0.5f, 0.5f);
            view.pivot = new Vector2(0.5f, 0.5f);
            view.anchoredPosition = Vector2.zero;
            view.sizeDelta = size;

            EnsureSurface(view, "VisualSurface", fill, edge, 2, true);

            VerticalLayoutGroup layout = view.GetComponent<VerticalLayoutGroup>();
            if (layout != null)
            {
                layout.padding = new RectOffset(padding, padding, padding, padding);
                layout.spacing = 12;
                layout.childAlignment = TextAnchor.UpperCenter;
                layout.childControlWidth = true;
                layout.childControlHeight = true;
                layout.childForceExpandWidth = true;
                layout.childForceExpandHeight = false;
            }
        }

        // MainMenuUI 的 Canvas 实际是嵌套在共享 UIRoot/UICanvas 之下的子 Canvas，不是独立根 Canvas。
        // 嵌套 Canvas 的 renderMode 由 Unity 强制跟随根 Canvas——这里如果手动赋值 renderMode，赋值会被
        // Unity 转发改写共享的根 Canvas（实测会把全局 UICanvas 从 ScreenSpaceCamera 冲成
        // ScreenSpaceOverlay，波及其他所有窗口）；这里再加的 CanvasScaler 对嵌套 Canvas 也完全不生效
        // （只有根 Canvas 的 CanvasScaler 真正参与缩放计算）。参考分辨率的纠正统一放在
        // GameApp.FixUiRootReferenceResolution() 里对共享根 Canvas 做一次，这里只保留对嵌套 Canvas
        // 真正有效的部分：同级绘制顺序。
        private static void ConfigureMenuCanvas(RectTransform canvasRoot)
        {
            Canvas canvas = canvasRoot.GetComponent<Canvas>();
            if (canvas == null)
            {
                return;
            }

            canvas.overrideSorting = true;
            canvas.sortingOrder = 100;
        }

        private void ConfigureMainActions(Color accent, Color text, Color muted, Color warning, Color danger)
        {
            StyleButton(_btnNew, accent, new Color(0.72f, 1f, 0.90f, 1f), new Color(0.02f, 0.10f, 0.10f, 1f), 58, true);
            StyleButton(_btnContinue, new Color(0.08f, 0.25f, 0.28f, 1f), accent, text, 46, false);
            if (_btnSandbox != null)
            {
                StyleButton(_btnSandbox, new Color(0.06f, 0.16f, 0.20f, 1f), new Color(0.22f, 0.54f, 0.58f, 1f), text, 46, false);
            }
            StyleButton(_btnLoad, new Color(0.06f, 0.16f, 0.20f, 1f), new Color(0.22f, 0.54f, 0.58f, 1f), text, 46, false);
            StyleButton(_btnSettings, new Color(0.06f, 0.16f, 0.20f, 1f), new Color(0.22f, 0.54f, 0.58f, 1f), text, 46, false);
            if (_btnAchievements != null)
            {
                StyleButton(_btnAchievements, new Color(0.06f, 0.16f, 0.20f, 1f), new Color(0.22f, 0.54f, 0.58f, 1f), text, 46, false);
            }
            StyleButton(_btnQuit, new Color(0.15f, 0.075f, 0.09f, 1f), danger, new Color(1f, 0.80f, 0.80f, 1f), 40, false);
            StyleButton(_btnBack, new Color(0.06f, 0.16f, 0.20f, 1f), new Color(0.22f, 0.54f, 0.58f, 1f), text, 42, false);
            StyleButton(_btnConfirmYes, new Color(0.40f, 0.14f, 0.12f, 1f), danger, new Color(1f, 0.85f, 0.84f, 1f), 48, true);
            StyleButton(_btnConfirmNo, new Color(0.06f, 0.16f, 0.20f, 1f), new Color(0.22f, 0.54f, 0.58f, 1f), text, 48, false);
            StyleButton(_btnSettingsBack, accent, new Color(0.72f, 1f, 0.90f, 1f), new Color(0.02f, 0.10f, 0.10f, 1f), 46, true);
            StyleButton(_btnResetAllDefaults, new Color(0.18f, 0.12f, 0.06f, 1f), warning, new Color(1f, 0.87f, 0.67f, 1f), 42, false);

            _textContinueReason.color = warning;
            _textContinueReason.alignment = TextAnchor.MiddleCenter;
            _textContinueReason.fontSize = 14;
            SetLayoutHeight(_textContinueReason.transform, 24, false);

            _textConfirmInfo.color = new Color(1f, 0.84f, 0.55f, 1f);
            _textConfirmInfo.alignment = TextAnchor.UpperCenter;
            _textConfirmInfo.horizontalOverflow = HorizontalWrapMode.Wrap;
            _textConfirmInfo.verticalOverflow = VerticalWrapMode.Overflow;
            SetLayoutHeight(_textConfirmInfo.transform, 150, false);
        }

        private void ConfigureSaveCards(Color text, Color muted, Color accent, Color warning)
        {
            for (int i = 0; i < _slotInfoTexts.Length; i++)
            {
                Transform card = _slotInfoTexts[i].transform.parent;
                EnsureSurface(card as RectTransform, "VisualSurface", new Color(0.035f, 0.10f, 0.13f, 0.96f), new Color(accent.r, accent.g, accent.b, 0.30f), 1, true);
                SetLayoutHeight(card, 142, false);
                _slotInfoTexts[i].color = text;
                _slotInfoTexts[i].fontSize = 16;
                _slotInfoTexts[i].alignment = TextAnchor.UpperLeft;
                _slotInfoTexts[i].horizontalOverflow = HorizontalWrapMode.Wrap;
                _slotInfoTexts[i].verticalOverflow = VerticalWrapMode.Overflow;
                StyleButton(_slotActionButtons[i], new Color(0.07f, 0.24f, 0.25f, 1f), accent, text, 42, false);
                // 槽位行是"信息文本(flexible) + 操作按钮(紧凑宽度)"布局；StyleButton 统一把按钮
                // flexibleWidth 设成 1 会让按钮抢占一半行宽，这里改回紧凑宽度，把空间让给信息文本。
                LayoutElement actionLayout = _slotActionButtons[i].GetComponent<LayoutElement>();
                actionLayout.flexibleWidth = 0;
                actionLayout.preferredWidth = 180;
                actionLayout.minWidth = 160;
                if (_slotManageButtons != null)
                {
                    // FG15-SYS-01：右侧一列小按钮（管理 / 复制种子 / 复制分享短码），与操作按钮同一配色、矮一号。
                    foreach (Button tool in new[] { _slotManageButtons[i], _slotCopySeedButtons[i], _slotCopyCodeButtons[i] })
                    {
                        StyleButton(tool, new Color(0.07f, 0.24f, 0.25f, 1f), accent, text, 34, false);
                        Text toolLabel = tool.GetComponentInChildren<Text>(true);
                        if (toolLabel != null)
                        {
                            toolLabel.fontSize = 14;
                        }
                    }
                }
            }
        }

        private void ConfigureSettings(Color text, Color muted, Color accent, Color edge, Color raised)
        {
            Transform columns = _tfSettings.Find("m_scroll_Settings/Viewport/m_tf_SettingsColumns");
            if (columns != null)
            {
                EnsureSurface(columns as RectTransform, "VisualSurface", new Color(0.025f, 0.075f, 0.095f, 0.78f), new Color(edge.r, edge.g, edge.b, 0.55f), 1, true);
            }

            SetLayoutHeight(_tfSettings.Find("m_text_SettingsInfo"), 42, false);
            SetLayoutHeight(_tfSettings.Find("m_scroll_Settings"), 0, true);

            string[] rows =
            {
                "m_tf_Settings/m_scroll_Settings/Viewport/m_tf_SettingsColumns/m_tf_SettingsColLeft",
                "m_tf_Settings/m_scroll_Settings/Viewport/m_tf_SettingsColumns/m_tf_SettingsColRight",
            };
            foreach (string path in rows)
            {
                Transform column = FindChild(path);
                if (column == null)
                {
                    continue;
                }

                foreach (Transform row in column)
                {
                    if (row.name.StartsWith("m_row_", StringComparison.Ordinal))
                    {
                        EnsureSurface(row as RectTransform, "VisualRow", raised, new Color(edge.r, edge.g, edge.b, 0.38f), 1, true);
                    }
                }
            }

            foreach (Toggle toggle in _tfSettings.GetComponentsInChildren<Toggle>(true))
            {
                Image background = toggle.targetGraphic as Image;
                if (background != null)
                {
                    background.color = new Color(0.04f, 0.13f, 0.16f, 1f);
                }
                Image checkmark = toggle.graphic as Image;
                if (checkmark != null)
                {
                    checkmark.color = accent;
                }
            }

            foreach (Slider slider in _tfSettings.GetComponentsInChildren<Slider>(true))
            {
                if (slider.fillRect != null)
                {
                    Image fill = slider.fillRect.GetComponent<Image>();
                    if (fill != null) fill.color = accent;
                }
                if (slider.handleRect != null)
                {
                    Image handle = slider.handleRect.GetComponent<Image>();
                    if (handle != null) handle.color = new Color(0.82f, 1f, 0.94f, 1f);
                }
            }

            foreach (Button rebind in _tfSettings.GetComponentsInChildren<Button>(true))
            {
                if (rebind.name.StartsWith("m_btn_Rebind_", StringComparison.Ordinal))
                {
                    StyleButton(rebind, new Color(0.06f, 0.21f, 0.23f, 1f), accent, text, 34, false);
                    // 同上：重绑按钮是行内的"当前键位"展示控件，不该抢占一半行宽。
                    LayoutElement rebindLayout = rebind.GetComponent<LayoutElement>();
                    rebindLayout.flexibleWidth = 0;
                    rebindLayout.preferredWidth = 140;
                    rebindLayout.minWidth = 120;
                }
            }
        }

        private void ConfigureTypography(Color text, Color muted, Color accent, Color warning)
        {
            foreach (Text label in _tfRoot.parent.GetComponentsInChildren<Text>(true))
            {
                label.raycastTarget = false;
                if (label.transform.parent != null && label.transform.parent.name.StartsWith("Visual", StringComparison.Ordinal))
                {
                    continue;
                }
                if (label.name.StartsWith("m_text_Header", StringComparison.Ordinal) || label.name == "m_text_SettingsInfo")
                {
                    label.color = accent;
                    label.fontStyle = FontStyle.Bold;
                    label.fontSize = 19;
                }
                else if (label.name.StartsWith("m_text_Label", StringComparison.Ordinal))
                {
                    label.color = muted;
                    label.fontSize = 15;
                }
                else if (label.name.Contains("Confirm"))
                {
                    label.color = warning;
                    label.fontSize = 17;
                }
                else if (label != _textContinueReason)
                {
                    label.color = text;
                }
            }
        }

        private static void StyleButton(Button button, Color fill, Color border, Color labelColor, int height, bool primary)
        {
            if (button == null)
            {
                return;
            }

            Image image = button.GetComponent<Image>();
            if (image != null)
            {
                image.color = fill;
                image.raycastTarget = true;
            }

            Outline outline = button.GetComponent<Outline>();
            if (outline == null)
            {
                outline = button.gameObject.AddComponent<Outline>();
            }
            outline.effectColor = border;
            outline.effectDistance = new Vector2(1f, -1f);

            ColorBlock colors = button.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.12f, 1.12f, 1.12f, 1f);
            colors.pressedColor = new Color(0.78f, 0.90f, 0.88f, 1f);
            colors.selectedColor = colors.highlightedColor;
            colors.disabledColor = new Color(0.50f, 0.54f, 0.55f, 0.65f);
            colors.colorMultiplier = 1f;
            button.colors = colors;

            LayoutElement element = button.GetComponent<LayoutElement>();
            if (element == null)
            {
                element = button.gameObject.AddComponent<LayoutElement>();
            }
            element.minHeight = height;
            element.preferredHeight = height;
            element.flexibleWidth = 1;

            Text label = button.GetComponentInChildren<Text>(true);
            if (label != null)
            {
                label.color = labelColor;
                label.fontSize = primary ? 18 : 16;
                label.fontStyle = primary ? FontStyle.Bold : FontStyle.Normal;
                label.alignment = TextAnchor.MiddleCenter;
                label.raycastTarget = false;
            }
        }

        private static void EnsureViewHeader(Transform parent, string name, string title, string subtitle, Font font, Color accent)
        {
            if (parent == null || parent.Find(name) != null)
            {
                return;
            }

            GameObject header = new GameObject(name, typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            header.transform.SetParent(parent, false);
            header.transform.SetSiblingIndex(1);

            VerticalLayoutGroup layout = header.GetComponent<VerticalLayoutGroup>();
            layout.spacing = 3;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            LayoutElement size = header.GetComponent<LayoutElement>();
            size.preferredHeight = 82;
            size.minHeight = 82;

            Text titleLabel = CreateHeaderText(header.transform, "Title", title, font, 34, FontStyle.Bold, accent);
            Text subtitleLabel = CreateHeaderText(header.transform, "Subtitle", subtitle, font, 13, FontStyle.Normal, new Color(accent.r, accent.g, accent.b, 0.72f));
            titleLabel.GetComponent<LayoutElement>().preferredHeight = 48;
            subtitleLabel.GetComponent<LayoutElement>().preferredHeight = 22;
        }

        private static Text CreateHeaderText(Transform parent, string name, string value, Font font, int fontSize, FontStyle style, Color color)
        {
            GameObject labelObject = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text), typeof(LayoutElement));
            labelObject.transform.SetParent(parent, false);
            Text label = labelObject.GetComponent<Text>();
            label.font = font;
            label.text = value;
            label.fontSize = fontSize;
            label.fontStyle = style;
            label.color = color;
            label.alignment = TextAnchor.MiddleCenter;
            label.raycastTarget = false;
            return label;
        }

        private static void SetLayoutHeight(Transform transform, int height, bool flexible)
        {
            if (transform == null)
            {
                return;
            }

            LayoutElement element = transform.GetComponent<LayoutElement>();
            if (element == null)
            {
                element = transform.gameObject.AddComponent<LayoutElement>();
            }
            element.minHeight = height;
            element.preferredHeight = height;
            element.flexibleHeight = flexible ? 1f : 0f;
            element.flexibleWidth = 1f;
        }

        private static void RebuildLayout(RectTransform transform)
        {
            if (transform != null && transform.gameObject.activeInHierarchy)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(transform);
            }
        }

        private static Image EnsureSurface(RectTransform parent, string name, Color fill, Color edge, int edgeWidth, bool firstSibling)
        {
            if (parent == null)
            {
                return null;
            }

            Transform existing = parent.Find(name);
            Image image;
            if (existing == null)
            {
                GameObject surface = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                surface.transform.SetParent(parent, false);
                image = surface.GetComponent<Image>();
                image.raycastTarget = false;
                LayoutElement layoutElement = surface.AddComponent<LayoutElement>();
                layoutElement.ignoreLayout = true;
                RectTransform rect = surface.GetComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
            }
            else
            {
                image = existing.GetComponent<Image>();
            }

            LayoutElement existingLayoutElement = image.GetComponent<LayoutElement>();
            if (existingLayoutElement != null)
            {
                existingLayoutElement.ignoreLayout = true;
            }

            if (firstSibling)
            {
                image.transform.SetAsFirstSibling();
            }
            image.color = fill;

            if (edgeWidth > 0)
            {
                Outline outline = image.GetComponent<Outline>();
                if (outline == null)
                {
                    outline = image.gameObject.AddComponent<Outline>();
                }
                outline.effectColor = edge;
                outline.effectDistance = new Vector2(edgeWidth, -edgeWidth);
            }

            return image;
        }

        private void SetView(MenuView view)
        {
            _tfRoot.gameObject.SetActive(view == MenuView.Root);
            _tfSlotList.gameObject.SetActive(view == MenuView.SlotList);
            _tfConfirmOverwrite.gameObject.SetActive(view == MenuView.ConfirmOverwrite);
            _tfSettings.gameObject.SetActive(view == MenuView.Settings);
            if (view != MenuView.NewGameSetup && UI.Kit.NewGamePanelUIToolkit.IsOpen)
            {
                UI.Kit.NewGamePanelUIToolkit.Close();
            }

            if (view == MenuView.Root)
            {
                RefreshRootView();
            }
            else if (view == MenuView.SlotList)
            {
                RefreshSlotList();
            }
            else if (view == MenuView.Settings)
            {
                RefreshSettingsView();
            }
            else
            {
                // 离开设置视图（进 SlotList/ConfirmOverwrite 都不该发生，但 Root 会）：
                // 取消任何正在进行的重绑监听/冲突确认，避免切走之后按键还在悄悄改键位。
                CancelRebindState();
            }
        }

        /// <summary>ER2-INPUT-01 AC-ACC-001：设置面板每次打开都从 <see cref="GameSettings"/>
        /// 拉最新值刷新控件——用 SetValueWithoutNotify，避免"读回填充"触发一次多余的 Save+广播。</summary>
        private void RefreshSettingsView()
        {
            _toggleEdgePan.SetIsOnWithoutNotify(GameSettings.EdgePanEnabled);
            _toggleScreenShake.SetIsOnWithoutNotify(GameSettings.ScreenShakeEnabled);
            _toggleFlashReduction.SetIsOnWithoutNotify(GameSettings.FlashReductionEnabled);
            _toggleSubtitles.SetIsOnWithoutNotify(GameSettings.SubtitlesEnabled);
            _toggleColorblindIcons.SetIsOnWithoutNotify(GameSettings.ColorblindSafeIconsEnabled);

            _sliderUiScale.SetValueWithoutNotify(GameSettings.UiScale);
            _sliderCameraSpeed.SetValueWithoutNotify(GameSettings.CameraSpeedMultiplier);
            _sliderMasterVolume.SetValueWithoutNotify(GameSettings.MasterVolume);
            _sliderMusicVolume.SetValueWithoutNotify(GameSettings.MusicVolume);
            _sliderSfxVolume.SetValueWithoutNotify(GameSettings.SfxVolume);
            _sliderUiVolume.SetValueWithoutNotify(GameSettings.UiVolume);

            RefreshKeybindLabels();
        }

        private void RefreshKeybindLabels()
        {
            foreach ((GameActionId action, string _) in RebindRows)
            {
                if (_rebindLabels.TryGetValue(action, out Text label))
                {
                    label.text = InputDisplay.ForAction(action);
                }
            }
        }

        // ── ER2-INPUT-01 / FG0-UX-01：键位重绑（点击→监听下一次按键→冲突弹确认框：覆盖或取消）──────

        private void OnRebindButtonClicked(GameActionId action)
        {
            CancelRebindState();
            _rebindListening = action;
            _rebindCapture.Reset();
            InputRouter.SetRebindCapture(true);
            _rebindLabels[action].text = Localization.GameText.Get("input.rebind.listening");
        }

        /// <summary>打开完整按键面板（UI Toolkit）。</summary>
        private void OnAllKeyBindingsClicked()
        {
            CancelRebindState();
            UI.Kit.KeyBindingsPanelUIToolkit.Open();
        }

        /// <summary>按根画布当前尺寸收紧各视图（尺寸没变时 O(1) 早退）。UI 缩放/窗口分辨率变化都会改变
        /// 根画布的参考坐标尺寸，所以在每帧回调里比较一次即可覆盖两种情况。</summary>
        private void FitViewsToCanvas(bool force)
        {
            Canvas canvas = (_tfRoot as RectTransform)?.GetComponentInParent<Canvas>();
            Canvas root = canvas != null ? canvas.rootCanvas : null;
            if (root == null)
            {
                return;
            }
            Vector2 canvasSize = ((RectTransform)root.transform).rect.size;
            if (!force && (canvasSize - _fittedCanvasSize).sqrMagnitude < 1f)
            {
                return;
            }
            _fittedCanvasSize = canvasSize;
            Vector2 limit = new Vector2(Mathf.Max(200f, canvasSize.x - ViewScreenMargin * 2f),
                Mathf.Max(200f, canvasSize.y - ViewScreenMargin * 2f));
            foreach (KeyValuePair<RectTransform, Vector2> pair in _viewDesignSizes)
            {
                if (pair.Key != null)
                {
                    pair.Key.sizeDelta = Vector2.Min(pair.Value, limit);
                }
            }
        }

        /// <summary>UIWindow 每帧回调；只有重绑监听/冲突确认中才做事，其余帧 O(1) 早退。</summary>
        /// <summary>FG15-UX-01：设置页上次同步到的设置版本号——在共享设置面板（“全部设置…”）或别处改了设置，回到这页时控件跟着变（两处一致）。</summary>
        private int _seenSettingsRevision = -1;

        protected override void OnUpdate()
        {
            FitViewsToCanvas(force: false);
            ApplyStaticTexts();
            if (_tfSettings != null && _tfSettings.gameObject.activeInHierarchy && _seenSettingsRevision != GameSettings.Revision && _rebindListening == null)
            {
                _seenSettingsRevision = GameSettings.Revision;
                RefreshSettingsView();
            }
            if (_rebindListening == null)
            {
                return;
            }

            GameActionId action = _rebindListening.Value;
            InputCapture.Result result = _rebindCapture.Poll(out InputChord chord);
            if (result == InputCapture.Result.Waiting)
            {
                return;
            }
            _rebindListening = null;
            InputRouter.SetRebindCapture(false);
            if (result == InputCapture.Result.Cancelled)
            {
                RefreshKeybindLabels();
                return;
            }
            // 与 UI Toolkit 按键面板同一套流程：冲突时弹确认框（覆盖 / 取消），必须保留按键的动作不能被抢。
            UI.Kit.KeyBindingFlow.Rebind(action, chord, _ => RefreshKeybindLabels());
            RefreshKeybindLabels();
        }

        /// <summary>取消监听/冲突确认。同时刷新键位标签——若上一个正在监听/等确认的按钮
        /// 不是本次触发者（玩家中途点了别的重绑按钮/离开设置面板），它的文字会卡在
        /// "按任意键…"/"覆盖…？"，必须在这里统一复位，不能指望调用方各自记得刷新。</summary>
        private void CancelRebindState()
        {
            if (_rebindListening != null)
            {
                InputRouter.SetRebindCapture(false);
            }
            _rebindListening = null;
            if (_rebindLabels.Count > 0)
            {
                RefreshKeybindLabels();
            }
        }

        private void OnResetAllDefaultsClicked()
        {
            CancelRebindState();
            GameSettings.ResetAllToDefault();
            RefreshSettingsView();
        }

        private void RefreshRootView()
        {
            // FG0-SAVE-01：一次刷新只读一遍各槽位（大存档读头部要几百毫秒），"继续"与原因都用这一份元数据。
            CampaignSlotMetadata[] metas = CampaignSaveService.GetAllSlotMetadata();
            int continueSlot = CampaignSaveService.ResolveContinueSlot(metas);
            bool canContinue = continueSlot >= 0;
            _btnContinue.interactable = canContinue;
            // AC-UI-002：禁用按钮必须同时给出不可用原因，不能只是灰掉。
            // FG0-SAVE-01：只有 Demo 存档时说明"Demo 存档不能继续"，而不是笼统的"没有存档"。
            _textContinueReason.text = canContinue ? string.Empty : CampaignSlotText.ContinueUnavailable(CampaignSaveService.AnyDemoSave(metas));
        }

        // ── FG15-SYS-01：存档列表分页 + 每张卡的“管理”（UI Toolkit 存档管理窗口）──────────────

        private int _slotPage;
        private int[] _pageSlots = { 0, 1, 2 };
        private Button _btnPagePrev;
        private Button _btnPageNext;
        private Text _textPage;
        private Button[] _slotManageButtons;
        private Text[] _slotManageLabels;
        /// <summary>FGR-SYS-007 / DEBT-FG0SAVE01-01：每张存档卡左侧的缩略图（贴图随刷新成对释放）。</summary>
        private RawImage[] _slotThumbs;
        private Texture2D[] _slotThumbTex;
        /// <summary>DEBT-FG3GEN01-02：每张存档卡的“复制种子 / 复制分享短码”。</summary>
        private Button[] _slotCopySeedButtons;
        private Button[] _slotCopyCodeButtons;

        private int PageSlotAt(int card) => card < _pageSlots.Length ? _pageSlots[card] : -1;

        /// <summary>当前页的槽位号（自检读）。</summary>
        internal int[] PageSlots => _pageSlots;

        /// <summary>“上一页 / 第 x / y 页 / 下一页”一行放在“返回”上面；每张卡左侧加缩略图，右侧加一列“管理 / 复制种子 / 复制分享短码”（复制现有按钮，布局交给布局组；文字走文本键）。</summary>
        private void BuildPagingAndManage()
        {
            Transform list = _btnBack.transform.parent;
            var row = new GameObject("m_tf_PageRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            row.transform.SetParent(list, false);
            row.transform.SetSiblingIndex(_btnBack.transform.GetSiblingIndex());
            var h = row.GetComponent<HorizontalLayoutGroup>();
            h.childControlWidth = true;
            h.childControlHeight = true;
            h.childForceExpandWidth = true;
            h.childForceExpandHeight = false; // 布局组强制撑满行高会无视按钮的 preferredHeight
            h.spacing = 12f;
            row.GetComponent<LayoutElement>().preferredHeight = 46f;
            _btnPagePrev = CloneButton(_btnBack, row.transform, "m_btn_PagePrev", () => ChangePage(-1));
            GameObject label = UnityEngine.Object.Instantiate(_slotActionLabels[0].gameObject, row.transform, false);
            label.name = "m_text_Page";
            _textPage = label.GetComponent<Text>();
            _textPage.text = string.Empty;
            _textPage.alignment = TextAnchor.MiddleCenter;
            _btnPageNext = CloneButton(_btnBack, row.transform, "m_btn_PageNext", () => ChangePage(1));
            int n = _slotActionButtons.Length;
            _slotManageButtons = new Button[n];
            _slotManageLabels = new Text[n];
            _slotThumbs = new RawImage[n];
            _slotThumbTex = new Texture2D[n];
            _slotCopySeedButtons = new Button[n];
            _slotCopyCodeButtons = new Button[n];
            for (int i = 0; i < n; i++)
            {
                int card = i;
                Transform cardRow = _slotActionButtons[i].transform.parent;
                _slotThumbs[i] = BuildThumb(cardRow, i);
                var tools = new GameObject($"m_tf_Slot{i}Tools", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
                tools.transform.SetParent(cardRow, false);
                var v = tools.GetComponent<VerticalLayoutGroup>();
                v.childControlWidth = true;
                v.childControlHeight = true;
                v.childForceExpandWidth = true;
                v.childForceExpandHeight = false;
                v.childAlignment = TextAnchor.MiddleCenter;
                v.spacing = 4f;
                LayoutElement toolsLayout = tools.GetComponent<LayoutElement>();
                toolsLayout.preferredWidth = 150f;
                toolsLayout.minWidth = 130f;
                toolsLayout.flexibleWidth = 0f;
                _slotManageButtons[i] = CloneButton(_slotActionButtons[i], tools.transform, $"m_btn_Slot{i}Manage", () => OnManageClicked(PageSlotAt(card)));
                _slotManageLabels[i] = _slotManageButtons[i].GetComponentInChildren<Text>(true);
                _slotCopySeedButtons[i] = CloneButton(_slotActionButtons[i], tools.transform, $"m_btn_Slot{i}CopySeed", () => CopyFromCard(PageSlotAt(card), false));
                _slotCopyCodeButtons[i] = CloneButton(_slotActionButtons[i], tools.transform, $"m_btn_Slot{i}CopyCode", () => CopyFromCard(PageSlotAt(card), true));
            }
        }

        /// <summary>卡片最左侧 160×90 的缩略图（与存档缩略图同比例）：外框交给布局组，里面的图固定尺寸居中，行高变化也不变形。</summary>
        private static RawImage BuildThumb(Transform cardRow, int i)
        {
            var box = new GameObject($"m_tf_Slot{i}Thumb", typeof(RectTransform), typeof(LayoutElement));
            box.transform.SetParent(cardRow, false);
            box.transform.SetSiblingIndex(0);
            var size = new Vector2(SaveThumbnail.Width / 2f, SaveThumbnail.Height / 2f);
            LayoutElement layout = box.GetComponent<LayoutElement>();
            layout.preferredWidth = layout.minWidth = size.x;
            layout.preferredHeight = layout.minHeight = size.y;
            layout.flexibleWidth = 0f;
            layout.flexibleHeight = 0f;
            var img = new GameObject($"m_raw_Slot{i}Thumb", typeof(RectTransform), typeof(RawImage));
            img.transform.SetParent(box.transform, false);
            var rt = (RectTransform)img.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = size;
            RawImage raw = img.GetComponent<RawImage>();
            raw.raycastTarget = false;
            raw.enabled = false;
            return raw;
        }

        /// <summary>存档卡上的复制：种子 / 分享短码进剪贴板，页码那一格显示“已复制”（下次刷新列表时换回页码）。</summary>
        private void CopyFromCard(int slotIndex, bool shareCode)
        {
            if (slotIndex < 0)
            {
                return;
            }
            CampaignSlotMetadata meta = CampaignSaveService.GetSlotMetadata(slotIndex);
            string text = shareCode ? CampaignSlotText.ShareCode(meta) : CampaignSlotText.SeedText(meta);
            if (meta.State == CampaignSlotState.Ready && CampaignSlotText.Copy(text) && _textPage != null)
            {
                _textPage.text = GameText.Format("save.manage.copied", text);
            }
        }

        private void SetCardThumb(int card, byte[] jpg)
        {
            if (_slotThumbTex[card] != null)
            {
                ReleaseTexture(_slotThumbTex[card]);
                _slotThumbTex[card] = null;
            }
            if (jpg != null)
            {
                var tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
                if (tex.LoadImage(jpg))
                {
                    _slotThumbTex[card] = tex;
                }
                else
                {
                    ReleaseTexture(tex);
                }
            }
            _slotThumbs[card].texture = _slotThumbTex[card];
            _slotThumbs[card].enabled = _slotThumbTex[card] != null;
        }

        private static void ReleaseTexture(Texture2D tex)
        {
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(tex);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        protected override void OnDestroy()
        {
            View.Presentation.MenuDiorama.NotifyClosed(); // S-43 PL-MENU-01
            if (_slotThumbTex != null)
            {
                for (int i = 0; i < _slotThumbTex.Length; i++)
                {
                    if (_slotThumbTex[i] != null)
                    {
                        ReleaseTexture(_slotThumbTex[i]);
                        _slotThumbTex[i] = null;
                    }
                }
            }
            base.OnDestroy();
        }

        private static Button CloneButton(Button template, Transform parent, string name, UnityEngine.Events.UnityAction onClick)
        {
            GameObject copy = UnityEngine.Object.Instantiate(template.gameObject, parent, false);
            copy.name = name;
            Button button = copy.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(onClick);
            Text t = copy.GetComponentInChildren<Text>(true);
            if (t != null)
            {
                t.text = string.Empty; // 文字由刷新按文本键写（不进静态文字表）
                t.name = name.Replace("m_btn_", "m_text_") + "Label"; // 克隆的标签不与模板按钮的标签同名（按名查找会拿错按钮的字）
            }
            return button;
        }

        private void ChangePage(int delta)
        {
            _slotPage += delta;
            RefreshSlotList();
        }

        private void OnManageClicked(int slotIndex)
        {
            if (slotIndex < 0)
            {
                return;
            }
            UI.Kit.SavePanelUIToolkit.OpenManage(slotIndex, LoadIntoSession, () =>
            {
                RefreshSlotList();
                RefreshRootView();
            });
        }

        /// <summary>打开主菜单时与云端对账（FGR-SYS-006）：有冲突就弹出冲突窗口，选完再刷新列表。没有云存档提供者时什么也不做。</summary>
        private void SyncCloudSaves()
        {
            if (!CloudSaveService.Available)
            {
                return;
            }
            CloudSyncReport report = CloudSaveService.Sync();
            if (report.Conflicts > 0)
            {
                UI.Kit.SavePanelUIToolkit.OpenConflicts(() =>
                {
                    RefreshRootView();
                    RefreshSlotList();
                });
            }
        }

        private void RefreshSlotList()
        {
            int[] listed = CampaignSaveService.ListedManualSlots();
            int pages = CampaignSaveService.PageCount(listed);
            _slotPage = Math.Max(0, Math.Min(_slotPage, pages - 1));
            _pageSlots = CampaignSaveService.PageSlots(listed, _slotPage);
            for (int i = 0; i < _slotActionButtons.Length; i++)
            {
                bool shown = i < _pageSlots.Length;
                _slotInfoTexts[i].transform.parent.gameObject.SetActive(shown);
                if (shown)
                {
                    RefreshSlotCard(_pageSlots[i], CampaignSaveService.GetSlotMetadata(_pageSlots[i]));
                }
            }
            if (_textPage != null)
            {
                _textPage.text = GameText.Format("save.page", _slotPage + 1, pages);
                _btnPagePrev.interactable = _slotPage > 0;
                _btnPageNext.interactable = _slotPage < pages - 1;
                _btnPagePrev.GetComponentInChildren<Text>(true).text = GameText.Get("save.page.prev");
                _btnPageNext.GetComponentInChildren<Text>(true).text = GameText.Get("save.page.next");
            }
        }

        private void RefreshSlotCard(int slotIndex, CampaignSlotMetadata meta)
        {
            int card = Array.IndexOf(_pageSlots, slotIndex);
            if (card < 0)
            {
                return; // 不在当前页
            }
            if (_slotManageButtons != null)
            {
                _slotManageLabels[card].text = GameText.Get("save.manage.open");
                _slotManageButtons[card].interactable = meta.State != CampaignSlotState.Empty || CampaignSaveService.PreservedFiles(slotIndex).Length > 0;
                bool ready = meta.State == CampaignSlotState.Ready;
                SetCardThumb(card, ready ? meta.ThumbnailJpg : null);
                _slotCopySeedButtons[card].interactable = ready;
                _slotCopySeedButtons[card].GetComponentInChildren<Text>(true).text = GameText.Get("save.manage.copy_seed");
                _slotCopyCodeButtons[card].interactable = ready && CampaignSlotText.ShareCode(meta) != null;
                _slotCopyCodeButtons[card].GetComponentInChildren<Text>(true).text = GameText.Get("save.manage.copy_code");
            }
            slotIndex = card; // 下面按卡片位置写文字
            // ERD-UI-001 + FG0-SAVE-01（FGR-SYS-007 / FGR-SYS-003）：存档卡显示幕、难度、种子、阶段、时长、区域、
            // 保存时间；坏档显示稳定原因与备份状态；Demo 存档明确提示不迁移。文字全部经 CampaignSlotText（文本键）。
            _slotInfoTexts[slotIndex].text = CampaignSlotText.CardText(meta);
            _slotActionButtons[slotIndex].interactable = CampaignSlotText.ActionEnabled(meta);
            _slotActionLabels[slotIndex].text = CampaignSlotText.ActionLabel(meta);
        }

        #region 事件

        private void OnNewClicked()
        {
            BeginNewInFreeSlot(false);
        }

        /// <summary>FG14-SBX-02（FGR-SBX-010“主菜单新增沙盒模式：从一张新地图开始，没有剧情”）：与“新建”同一套选槽 / 覆盖确认，设置面板多出沙盒设置。</summary>
        private void OnSandboxClicked()
        {
            BeginNewInFreeSlot(true);
        }

        private void BeginNewInFreeSlot(bool sandbox)
        {
            // FG15-SYS-01：手动槽不限——总有一个磁盘上没有任何同族文件的空槽，“新建”直接用它，不再出现“三槽都满时覆盖”。
            int emptySlot = CampaignSaveService.NextFreeSlot();
            if (emptySlot >= 0)
            {
                StartNewCampaign(emptySlot, sandbox);
                return;
            }

            // 三槽全满：按 STORY-EXECUTION-CARDS.md 要求，覆盖写入前先展示原档信息并二次确认；
            // 取消不改任何文件（Save 只在 OnConfirmYesClicked 里才会被调用）。
            // FG0-SAVE-01：优先占用读不了、也没有可读备份的槽位（Demo 存档 / 坏档 / 版本更新的存档，原文件另存保留），
            // 都没有时才覆盖槽位 1 的可读战役（多槽选择 UI 属于 FG15-SYS-01，DEBT-FG0SAVE01-02）。
            CampaignSlotMetadata[] metas = CampaignSaveService.GetAllSlotMetadata();
            CampaignSlotMetadata target = metas.FirstOrDefault(CampaignSlotText.StartsNewInSlot) ?? metas[0];
            ConfirmNewInSlot(target, MenuView.Root, sandbox);
        }

        /// <summary>在已有文件的槽位新建战役前先确认（B04）：可读存档显示摘要；Demo / 读不出的存档写明原文件会另存为
        /// *.keep-* 保留（永不自动删除存档）。</summary>
        private void ConfirmNewInSlot(CampaignSlotMetadata meta, MenuView returnView, bool sandbox)
        {
            _pendingOverwriteSlot = meta.SlotIndex;
            _pendingSandbox = sandbox;
            _confirmReturnView = returnView;
            _textConfirmInfo.text = CampaignSlotText.OverwriteConfirm(meta);
            SetView(MenuView.ConfirmOverwrite);
        }

        private void OnContinueClicked()
        {
            int slot = CampaignSaveService.ResolveContinueSlot();
            if (slot < 0)
            {
                return;
            }

            LoadIntoSession(slot);
        }

        private void OnLoadClicked()
        {
            SetView(MenuView.SlotList);
        }

        private void OnSettingsClicked()
        {
            SetView(MenuView.Settings);
        }

        private void OnSettingsBackClicked()
        {
            SetView(MenuView.Root);
        }

        private void OnBackClicked()
        {
            SetView(MenuView.Root);
        }

        private void OnQuitClicked()
        {
            Log.Info("[MainMenuUI] 玩家点击退出。");
            // 编辑器内 Application.Quit() 官方文档定义为无操作（不会中断 Play Mode），
            // 正式 Windows 构建里会真正退出进程。
            Application.Quit();
        }

        private void OnSlotActionClicked(int slotIndex)
        {
            CampaignSlotMetadata meta = CampaignSaveService.GetSlotMetadata(slotIndex);
            switch (meta.State)
            {
                case CampaignSlotState.Empty:
                    StartNewCampaign(slotIndex, false);
                    break;
                case CampaignSlotState.Ready:
                    LoadIntoSession(slotIndex);
                    break;
                case CampaignSlotState.Corrupt:
                case CampaignSlotState.Incompatible:
                    // FGR-SYS-003"提供读取备份的选项"：备份可读取时恢复备份，坏掉的主档另存为 *.keep-corrupt-*。
                    // 头部可读但读档失败过的主档，GetSlotMetadata 已按读档结果报成损坏（不会再走 Ready 反复读坏档）。
                    if (meta.HasBackup)
                    {
                        bool restored = CampaignSaveService.RestoreFromBak(slotIndex, out string kept);
                        Log.Info($"[MainMenuUI] 槽位 {slotIndex} 读取备份：{(restored ? "成功" : "失败")}；原主档保留为 {kept ?? "（无）"}");
                        RefreshSlotList();
                    }
                    else
                    {
                        // 读不了、备份也不可用：新建于此槽（先确认，原文件另存保留）。
                        ConfirmNewInSlot(meta, MenuView.SlotList, false);
                    }
                    break;
                case CampaignSlotState.DemoSave:
                    // Demo 存档不迁移（FGR-ARC-008）：不能读取，但可以在此槽新建（先确认，Demo 文件另存保留）。
                    ConfirmNewInSlot(meta, MenuView.SlotList, false);
                    break;
            }
        }

        private void OnConfirmYesClicked()
        {
            int slot = _pendingOverwriteSlot;
            bool sandbox = _pendingSandbox;
            _pendingOverwriteSlot = -1;
            _pendingSandbox = false;
            if (slot >= 0)
            {
                StartNewCampaign(slot, sandbox);
            }
            else
            {
                SetView(_confirmReturnView);
            }
        }

        private void OnConfirmNoClicked()
        {
            // 取消不改文件：这里全程没有调用过 CampaignSaveService.Save。
            _pendingOverwriteSlot = -1;
            _pendingSandbox = false;
            SetView(_confirmReturnView);
        }

        #endregion

        private int FindFirstEmptySlot()
        {
            for (int i = 0; i < CampaignSaveService.SlotCount; i++)
            {
                if (CampaignSaveService.GetSlotMetadata(i).State == CampaignSlotState.Empty)
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// FG3-GEN-01（FGR-GEN-001、070、071）：选好存档槽后先打开新游戏设置（种子、随机种子、世界设置、分享短码），
        /// 玩家点“开始”才创建战役；“返回” / Esc 回到主菜单，不写任何文件。
        /// </summary>
        private void StartNewCampaign(int slotIndex, bool sandbox)
        {
            SetView(MenuView.NewGameSetup);
            if (sandbox)
            {
                UI.Kit.NewGamePanelUIToolkit.OpenSandbox(
                    (seed, settings, difficulty, sandbox, noGuarantee) => CreateNewCampaign(slotIndex, seed, settings, difficulty, sandbox, noGuarantee),
                    () => SetView(MenuView.Root));
                return;
            }
            UI.Kit.NewGamePanelUIToolkit.Open(
                (seed, settings, difficulty) => CreateNewCampaign(slotIndex, seed, settings, difficulty),
                () => SetView(MenuView.Root));
        }

        /// <summary>
        /// 新建战役的存档状态（主菜单“开始”的建档部分；不保存、不进场景）。自检直接调用它覆盖“选严酷 / 自定义开局 → 写进存档”这条真实路径（FG6-DEF-09 复审 P2）。
        /// </summary>
        public static CampaignState BuildNewCampaignState(string campaignId, int seed, Campaign.WorldGen.WorldSettings settings, Campaign.Defense.DifficultyChoice difficulty) =>
            BuildNewCampaignState(campaignId, seed, settings, difficulty, null, false);

        /// <summary>FG14-SBX-02：<paramref name="sandbox"/> 不为 null = 沙盒新档（沙盒设置、起始区关闭保证在难度 / 世界 / 研究开局之后写入）。</summary>
        public static CampaignState BuildNewCampaignState(string campaignId, int seed, Campaign.WorldGen.WorldSettings settings, Campaign.Defense.DifficultyChoice difficulty,
            SandboxSetup sandbox, bool noStartGuarantee)
        {
            // ER1-SAVE-02：种子由新游戏设置给出（默认一颗 CSPRNG 一次性种子，DEBT-ER1SAVE01-05）；
            // 之后全部确定性消费统一走 CampaignRandomService.CreateRng(state)。
            // FG6-DEF-09（FGR-DEF-060）：难度由新游戏设置给出（预设或自定义三个倍率），开局难度写进存档。
            Campaign.Defense.DifficultyChoice chosen = Campaign.Defense.DifficultyService.Normalize(difficulty);
            CampaignState state = CampaignState.CreateNew(campaignId, chosen.Id, seed);
            Campaign.Defense.DifficultyService.ApplyNewGame(state, chosen);
            // FG3-GEN-01：世界设置与生成器版本（导入旧版本短码时 = 短码里的版本，保证世界相同）。
            Campaign.WorldGen.WorldGenService.ApplyNewGameWorld(state, seed, settings);
            // FG5-E2E-01（DEBT-FG5RND01-08）：新档开局带来的技术数据（过渡初值，够研究研发树开放前开局就能建造的内容；ADR-QA-022）。
            Campaign.Economy.ResearchService.ApplyNewGameStart(state);
            if (sandbox != null)
            {
                SandboxService.ApplyNewGame(state, sandbox, noStartGuarantee);
            }
            return state;
        }

        private void CreateNewCampaign(int slotIndex, int seed, Campaign.WorldGen.WorldSettings settings, Campaign.Defense.DifficultyChoice difficulty,
            SandboxSetup sandbox = null, bool noStartGuarantee = false)
        {
            if (Application.isPlaying)
            {
                GameLogic.Stage.WorldLoadingPipeline.StartNewCampaignAsync(
                    slotIndex,
                    seed,
                    settings,
                    difficulty,
                    sandbox,
                    noStartGuarantee,
                    Close,
                    _ => SetView(MenuView.Root)).Forget();
                return;
            }

            string campaignId = Guid.NewGuid().ToString("N");
            CampaignState state = BuildNewCampaignState(campaignId, seed, settings, difficulty, sandbox, noStartGuarantee);
            if (Terrain.TerrainV6CampaignBridge.EnableGenV6ForPlayerNewGame && state?.Grid != null)
            {
                state.Grid.TerrainSourceId = Terrain.TerrainV6GridSource.Id;
            }

            SaveResult result = CampaignSaveService.Save(slotIndex, state, SaveReason.NewCampaign);
            if (!result.Success)
            {
                Log.Warning($"[MainMenuUI] 新建战役保存失败（{result.Outcome}）：{result.Message}");
                SetView(MenuView.Root);
                return;
            }

            // ER1-ID-01：新战役必须清空上一局残留的机器身份分配器状态（AC-LIFE-002：
            // 新战役绝不继承上一战役的机器/控制记录）。哪怕本机进程从未跑过上一局，
            // 这里也无条件重置，不依赖"这是第一次进程内新建"这种脆弱判断。
            MachineRegistry.ResetForNewCampaign();

            CampaignSession.Set(slotIndex, state);
            // FG2-FW-05：订阅芯片入账 → 图鉴解锁，并按本存档补解锁（开局播种的芯片）。
            GameLogic.Campaign.Signal.FirmwareLibrary.OnCampaignEntered(state);
            GameLogic.Campaign.Env.HeritageService.OnCampaignEntered(state); // FG8-EXP-04：遗产挑遗迹点、图鉴补解锁
            GameLogic.Narrative.NarrativeService.OnCampaignEntered(state); // FG9-NAR-01：新游戏触发开场演出、待播演出接着播（已玩过的存档不补播）
            GameLogic.Campaign.Act1PacingService.OnCampaignEntered(state); // FG9-ACT1-01：第一幕节奏台账（新游戏记 0:00；旧档按事实补记）
            Log.Info($"[MainMenuUI] 新战役已创建：campaignId={campaignId} slot={slotIndex} phase={state.CampaignPhase}");

            // ER2-SCENE-01：新战役进入归还谷地正式场景。
            Close();
            GameLogic.Stage.GameRoot.StartHomeValley();
        }

        private void LoadIntoSession(int slotIndex)
        {
            if (Application.isPlaying)
            {
                GameLogic.Stage.WorldLoadingPipeline.LoadCampaignFromSlotAsync(
                    slotIndex,
                    Close,
                    failResult => ShowRestoreFailureOnSlotCard(slotIndex, failResult)).Forget();
                return;
            }

            // ER1-SAVE-02：不再自己串 CampaignSaveService.Load + MachineRegistry.LoadFromCampaignState——
            // 统一走 CampaignRestoreOrchestrator，固定 ERD-SAV-003 恢复顺序，任一步致命失败原地中止，
            // 不触碰 CampaignSession，磁盘原档/备份不受影响。
            RestoreResult result = CampaignRestoreOrchestrator.Restore(slotIndex);
            if (!result.Success)
            {
                ShowRestoreFailureOnSlotCard(slotIndex, result);
                return;
            }

            if (result.Warnings.Length > 0)
            {
                Log.Info($"[MainMenuUI] 槽位 {slotIndex} 恢复编排完成，{result.Warnings.Length} 条非致命提示：" +
                    string.Join(" | ", result.Warnings));
            }

            CampaignSession.Set(slotIndex, result.State);
            // FG2-FW-05：读档后按本存档补解锁图鉴（旧存档里已持有的芯片），悬停提示的图鉴链接不再显示“？？？”。
            GameLogic.Campaign.Signal.FirmwareLibrary.OnCampaignEntered(result.State);
            GameLogic.Campaign.Env.HeritageService.OnCampaignEntered(result.State); // FG8-EXP-04
            GameLogic.Narrative.NarrativeService.OnCampaignEntered(result.State); // FG9-NAR-01：新游戏触发开场演出、待播演出接着播（已玩过的存档不补播）
            GameLogic.Campaign.Act1PacingService.OnCampaignEntered(result.State); // FG9-ACT1-01：第一幕节奏台账（新游戏记 0:00；旧档按事实补记）
            Log.Info($"[MainMenuUI] 已读取战役：campaignId={result.State.CampaignId} slot={slotIndex} " +
                $"phase={result.State.CampaignPhase}");

            // ER2-SCENE-01："继续"与"读取"都走恢复语义（不是新局）——Controller 内部按已有
            // RegionRecord/MachineRecord 复用，不重复播种。DEBT-ER6REGION01-01：按存档所在区域恢复，
            // 在远征区域存档退出的玩家不再被送回归还谷地。
            Close();
            GameLogic.Stage.GameRoot.ResumeCampaign();

            // FG0-SAVE-01（FGR-SYS-004）：读档时内容迁移（已移除内容转成废料等）的通知，进入游戏后逐条提示（超过字幕上限时
            // 最后一条合并为"另有 N 条"）；同一批通知已写入 CampaignState.SaveHistory，供通知中心历史回看（FG0-UX-01）。
            SaveContentReconciler.RaiseLoadNotices(result.Notices);
        }

        private void ShowRestoreFailureOnSlotCard(int slotIndex, RestoreResult result)
        {
            Log.Warning($"[MainMenuUI] 槽位 {slotIndex} 恢复编排在 {result.FailedStep} 步骤失败：{result.Message}");
            SetView(MenuView.SlotList);
            RefreshSlotList();
            // 安全错误页：复用槽位卡片显示稳定原因 + "读取备份"（备份不可读则禁用），不做任何写入或状态切换。
            CampaignSlotMetadata failMeta = CampaignSaveService.GetSlotMetadata(slotIndex);
            if (failMeta.State == CampaignSlotState.Ready)
            {
                CampaignSaveService.RecordLoadFailure(slotIndex, result.Reason, result.FileSchemaVersion);
                failMeta = CampaignSaveService.GetSlotMetadata(slotIndex);
            }
            RefreshSlotCard(slotIndex, failMeta);
        }
    }
}
