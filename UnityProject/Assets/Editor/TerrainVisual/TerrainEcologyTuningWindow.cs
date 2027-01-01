// TerrainEcologyTuningWindow — 统一地形与星球实时调参台
// 支持：3 级可折叠目录树、顶部一键收起迷你栏、每条参数独立 ↺ 还原出厂、分组已改 N 项与整组还原、
// 草原生态 + 物理水体联动、全元素平滑缓动、稀疏云层与太空星球调参、防抖 0.25s 自动保存及扩展地形插件槽。

using System;
using System.IO;
using BinGames.TerrainVisual.GenV6;
using UnityEditor;
using UnityEngine;

namespace BinGames.TerrainVisual.Editor
{
    public sealed class TerrainEcologyTuningWindow : EditorWindow
    {
        private const float AutoSaveDebounceSeconds = 0.25f;
        private const int Level1Count = 4;
        private const int Level2Count = 15;

        private TerrainEcologyProfile _profile;
        private TerrainWaterProfile _waterProfile;
        private Material _waterMaterial;
        private TerrainTuningDrawContext _drawContext;

        private Vector2 _scroll;
        private bool _panelCollapsed;
        private bool _pendingTerrainRegen;
        private bool _dirtyEcoAsset;
        private bool _dirtyWaterAsset;
        private bool _dirtyWaterMatAsset;
        private double _lastDirtyTime;
        private string _statusMessage = "";
        private MessageType _statusType = MessageType.Info;
        private string _searchFilter = "";
        private bool _showAdvancedWaterDetails;

        // 一级展开：默认展开草原地形、缓动与云层星球；扩展目录默认展开便于直观看到预留槽
        private readonly bool[] _l1Expanded = { true, true, true, false };

        // 二级展开（0..6 属草原地形；7..10 属平滑缓动；11..14 属云层与太空星球，14 置顶）
        private readonly bool[] _l2Expanded =
        {
            true, false, false, false, false, false, false,
            true, false, false, true,
            true, true, true, true,
        };

        private static readonly string[] Level1Titles =
        {
            "草原地形（地球 · 当前激活）",
            "镜头拉近拉远：全元素平滑缓动（零瞬切）",
            "云层与太空星球（无缝轨道视角）",
            "扩展地形目录（预留新地貌/异星）",
        };

        private static readonly string[] Level2Titles =
        {
            // 一级 0：草原地形（0..6）
            "草地距离防噪点缩放（含最小/最大限制与比例）",
            "草地生态与风浪",
            "水体全套参数",
            "山体地质雪线碎石",
            "树木灌木与缩放",
            "地表贴图道路遗迹与构图",
            "光照大气与后期色调",
            // 一级 1：平滑缓动（7..10）
            "草与水生植物小摆件缓动",
            "树木立体 ↔ 远树交叉与终隐",
            "水面与地表贴图平滑过渡",
            "地面连续曲率弯曲与星球融接",
            // 一级 2：云层与星球（11..14）
            "高空稀疏飘浮穿云层",
            "星球悬浮气旋云壳与投影",
            "星球高清卫星地表与天蓝大气",
            "真 3D 星球核心尺寸与细分（实时）",
        };

        [MenuItem("BinGames/地形/自然生态实时调参台", false, 320)]
        public static void Open()
        {
            var win = GetWindow<TerrainEcologyTuningWindow>("自然生态实时调参台");
            win.minSize = new Vector2(460f, 44f);
        }

        private void OnEnable()
        {
            minSize = new Vector2(460f, 44f);
            _drawContext = new TerrainTuningDrawContext
            {
                MarkLiveDirty = () => { },
                MarkTileDirty = () => { },
                MarkRegenDirty = () => _pendingTerrainRegen = true,
                MarkWaterDirty = () => MarkWaterChanged(),
            };
            EnsureAssetsLoaded();
            if (_profile != null)
            {
                _profile.ClampAll();
                _profile.ApplyToRuntime(notifyLive: true, notifyTiles: false);
            }
            if (_waterProfile != null && _waterProfile.EnableLiveOverride)
            {
                _waterProfile.ApplyLiveShaderGlobals();
            }
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            FlushPendingAutoSave(silent: true);
        }

        private void OnLostFocus()
        {
            FlushPendingAutoSave(silent: false);
        }

        private void OnEditorUpdate()
        {
            if (!_dirtyEcoAsset && !_dirtyWaterAsset && !_dirtyWaterMatAsset) return;
            if (EditorApplication.timeSinceStartup - _lastDirtyTime >= AutoSaveDebounceSeconds)
            {
                FlushPendingAutoSave(silent: false);
                Repaint();
            }
        }

        private void EnsureAssetsLoaded()
        {
            if (_profile == null)
            {
                _profile = AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
                if (_profile == null)
                {
                    string[] guids = AssetDatabase.FindAssets("t:TerrainEcologyProfile");
                    if (guids != null && guids.Length > 0)
                    {
                        _profile = AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(AssetDatabase.GUIDToAssetPath(guids[0]));
                    }
                }
            }

            if (_waterProfile == null)
            {
                _waterProfile = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>(WaterStylePresetTool.WaterProfilePath);
                if (_waterProfile == null)
                {
                    string[] wGuids = AssetDatabase.FindAssets("t:TerrainWaterProfile");
                    if (wGuids != null && wGuids.Length > 0)
                    {
                        _waterProfile = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>(AssetDatabase.GUIDToAssetPath(wGuids[0]));
                    }
                }
            }

            if (_waterMaterial == null)
            {
                _waterMaterial = AssetDatabase.LoadAssetAtPath<Material>(WaterStylePresetTool.TargetMaterialPath);
            }
        }

        private void OnGUI()
        {
            EnsureAssetsLoaded();
            if (_drawContext == null)
            {
                _drawContext = new TerrainTuningDrawContext();
            }
            _drawContext.SearchFilter = _searchFilter;

            int totalModified = CountTotalModified();

            // ── 顶部单行迷你工具条（始终显示；收起时仅保留这一行） ──
            DrawMiniTopBar(totalModified);
            if (_panelCollapsed) return;

            if (_profile == null)
            {
                EditorGUILayout.HelpBox(
                    "尚未找到地形与星球配置文件（TerrainEcologyProfile）。点击下方按钮即可一键创建默认配置并开始实时调参。",
                    MessageType.Warning);
                if (GUILayout.Button("一键创建默认自然生态配置 (planet_earth_ecology_profile.asset)", GUILayout.Height(34f)))
                {
                    CreateDefaultProfileAsset();
                }
                return;
            }

            DrawHeaderActionBar();
            DrawPresetAndIoBar();

            // 搜索栏与全展/全收
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("快速筛选：", GUILayout.Width(64f));
            _searchFilter = EditorGUILayout.TextField(_searchFilter, EditorStyles.toolbarSearchField);
            if (!string.IsNullOrEmpty(_searchFilter) && GUILayout.Button("×", EditorStyles.toolbarButton, GUILayout.Width(22f)))
            {
                _searchFilter = "";
                GUI.FocusControl(null);
            }
            if (GUILayout.Button("全展", EditorStyles.toolbarButton, GUILayout.Width(42f)))
            {
                SetAllExpanded(true);
            }
            if (GUILayout.Button("全收", EditorStyles.toolbarButton, GUILayout.Width(42f)))
            {
                SetAllExpanded(false);
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_statusMessage))
            {
                EditorGUILayout.HelpBox(_statusMessage, _statusType);
            }

            bool anyLiveChanged = false;
            bool anyTileChanged = false;
            bool anyRegenChanged = false;
            bool anyWaterChanged = false;

            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            // ── 一级 1：草原地形（地球 · 当前激活） ──
            int l1Mod0 = CountLevel1Modified(0);
            if (BeginLevel1(0, l1Mod0))
            {
                if (BeginLevel2(0, CountGroupModified(0)))
                {
                    DrawGroup0_GrassDistanceScale(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(1, CountGroupModified(1)))
                {
                    DrawGroup1_GrassEcoAndWind(ref anyLiveChanged, ref anyTileChanged, ref anyRegenChanged);
                    EndLevel2();
                }
                if (BeginLevel2(2, CountGroupModified(2)))
                {
                    DrawGroup2_WaterFullSuite(ref anyLiveChanged, ref anyWaterChanged);
                    EndLevel2();
                }
                if (BeginLevel2(3, CountGroupModified(3)))
                {
                    DrawGroup3_MountainGeologySnow(ref anyLiveChanged, ref anyTileChanged, ref anyRegenChanged);
                    EndLevel2();
                }
                if (BeginLevel2(4, CountGroupModified(4)))
                {
                    DrawGroup4_TreesShrubsScale(ref anyLiveChanged, ref anyTileChanged, ref anyRegenChanged);
                    EndLevel2();
                }
                if (BeginLevel2(5, CountGroupModified(5)))
                {
                    DrawGroup5_GroundRoadsComposition(ref anyLiveChanged, ref anyTileChanged, ref anyRegenChanged);
                    EndLevel2();
                }
                if (BeginLevel2(6, CountGroupModified(6)))
                {
                    DrawGroup6_LightingAtmoPost(ref anyLiveChanged);
                    EndLevel2();
                }
                EndLevel1();
            }

            // ── 一级 2：镜头拉近拉远：全元素平滑缓动（零瞬切） ──
            int l1Mod1 = CountLevel1Modified(1);
            if (BeginLevel1(1, l1Mod1))
            {
                if (BeginLevel2(7, CountGroupModified(7)))
                {
                    DrawGroup7_GrassAquaticMinorFade(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(8, CountGroupModified(8)))
                {
                    DrawGroup8_TreeAndMajorFade(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(9, CountGroupModified(9)))
                {
                    DrawGroup9_WaterAndGroundFade(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(10, CountGroupModified(10)))
                {
                    DrawGroup10_CurvatureAndGlobeBlend(ref anyLiveChanged);
                    EndLevel2();
                }
                EndLevel1();
            }

            // ── 一级 3：云层与太空星球（无缝轨道视角） ──
            int l1Mod2 = CountLevel1Modified(2);
            if (BeginLevel1(2, l1Mod2))
            {
                if (BeginLevel2(14, CountGroupModified(14)))
                {
                    DrawGroup14_RealPlanetCore(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(11, CountGroupModified(11)))
                {
                    DrawGroup11_SparseCloudLayer(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(12, CountGroupModified(12)))
                {
                    DrawGroup12_OrbitalCloudShell(ref anyLiveChanged);
                    EndLevel2();
                }
                if (BeginLevel2(13, CountGroupModified(13)))
                {
                    DrawGroup13_OrbitalSurfaceAndAtmo(ref anyLiveChanged);
                    EndLevel2();
                }
                EndLevel1();
            }

            // ── 一级 4：扩展地形目录（预留新地貌/异星） ──
            int l1Mod3 = CountLevel1Modified(3);
            if (BeginLevel1(3, l1Mod3))
            {
                DrawExtensionSections();
                EndLevel1();
            }

            EditorGUILayout.EndScrollView();

            if (anyLiveChanged || anyTileChanged || anyRegenChanged)
            {
                ApplyEcologyChanges(anyLiveChanged, anyTileChanged, anyRegenChanged);
            }
            if (anyWaterChanged)
            {
                MarkWaterChanged();
            }
        }

        private void DrawMiniTopBar(int totalModified)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("地形与星球实时调参台", EditorStyles.boldLabel);

            Color prevColor = GUI.contentColor;
            if (totalModified > 0)
            {
                GUI.contentColor = new Color(1.0f, 0.82f, 0.38f);
            }
            GUILayout.Label($"已改 {totalModified} 项", EditorStyles.miniLabel, GUILayout.Width(68f));
            GUI.contentColor = prevColor;

            GUILayout.FlexibleSpace();

            if (GUILayout.Button(_panelCollapsed ? "展开 ▼" : "收起 ▲", EditorStyles.toolbarButton, GUILayout.Width(60f)))
            {
                _panelCollapsed = !_panelCollapsed;
                if (!docked)
                {
                    Rect pos = position;
                    pos.height = _panelCollapsed ? 44f : Mathf.Max(680f, pos.height);
                    position = pos;
                }
            }

            using (new EditorGUI.DisabledScope(_profile == null && _waterProfile == null))
            {
                Color prevBg = GUI.backgroundColor;
                if (totalModified > 0) GUI.backgroundColor = new Color(0.95f, 0.62f, 0.40f);
                if (GUILayout.Button("全部还原", EditorStyles.toolbarButton, GUILayout.Width(64f)))
                {
                    ConfirmAndResetAllToFactory();
                }
                GUI.backgroundColor = prevBg;
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawHeaderActionBar()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("生态配置：", GUILayout.Width(64f));
            EditorGUI.BeginChangeCheck();
            _profile = (TerrainEcologyProfile)EditorGUILayout.ObjectField(_profile, typeof(TerrainEcologyProfile), false);
            if (EditorGUI.EndChangeCheck() && _profile != null)
            {
                _profile.ClampAll();
                _profile.ApplyToRuntime(notifyLive: true, notifyTiles: true);
                _pendingTerrainRegen = false;
            }
            GUILayout.Label("水体：", GUILayout.Width(38f));
            EditorGUI.BeginChangeCheck();
            _waterProfile = (TerrainWaterProfile)EditorGUILayout.ObjectField(_waterProfile, typeof(TerrainWaterProfile), false, GUILayout.Width(170f));
            if (EditorGUI.EndChangeCheck() && _waterProfile != null && _waterProfile.EnableLiveOverride)
            {
                _waterProfile.ApplyLiveShaderGlobals();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(3f);
            EditorGUILayout.BeginHorizontal();
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = _pendingTerrainRegen ? new Color(0.32f, 0.85f, 0.45f) : new Color(0.42f, 0.72f, 0.92f);
            string rebuildLabel = _pendingTerrainRegen
                ? "★ 应用规则并重新生成地形（有未生效改动）"
                : "应用规则并重新生成地形";
            if (GUILayout.Button(rebuildLabel, GUILayout.Height(28f)))
            {
                FlushPendingAutoSave(silent: true);
                AssetDatabase.SaveAssets();
                _pendingTerrainRegen = false;
                _profile.RequestRegenerateTerrain();
                SetStatus($"已按「{_profile.PresetLabel}」规则重新生成当前场景地形。", MessageType.Info);
                SceneView.RepaintAll();
            }
            GUI.backgroundColor = new Color(0.95f, 0.78f, 0.36f);
            if (GUILayout.Button("一键拍对比图", GUILayout.Width(104f), GUILayout.Height(28f)))
            {
                FlushPendingAutoSave(silent: true);
                AssetDatabase.SaveAssets();
                _profile.RequestCaptureCompare();
                SetStatus("已触发多套预设对比截图。", MessageType.Info);
            }
            GUI.backgroundColor = new Color(0.95f, 0.62f, 0.42f);
            if (GUILayout.Button("全部还原出厂默认", GUILayout.Width(122f), GUILayout.Height(28f)))
            {
                ConfirmAndResetAllToFactory();
            }
            GUI.backgroundColor = prevBg;
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawPresetAndIoBar()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("生态预设：", GUILayout.Width(64f));
            if (GUILayout.Button("默认草原")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.GhibliPrairieDefault);
            if (GUILayout.Button("茂密森林")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.DenseForestValley);
            if (GUILayout.Button("多岩浅滩")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.RockyBraidedShoal);
            if (GUILayout.Button("荒野高草")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.WildOvergrownMeadow);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("构图风格：", GUILayout.Width(64f));
            if (GUILayout.Button($"半写实整理{(_profile.CompositionStyleLabel == "半写实艺术整理" ? " ✓" : "")}"))
                ApplyCompositionStyleAndRebuild(TerrainCompositionStyleVisualPreset.StylizedOrganizedSemiReal);
            if (GUILayout.Button($"清爽风格化{(_profile.CompositionStyleLabel == "清爽风格化" ? " ✓" : "")}"))
                ApplyCompositionStyleAndRebuild(TerrainCompositionStyleVisualPreset.CleanStylizedPrairie);
            if (GUILayout.Button("另存预设", GUILayout.Width(68f))) SaveAsNewPresetAsset();
            if (GUILayout.Button("导出JSON", GUILayout.Width(68f))) ExportPresetJson();
            if (GUILayout.Button("导入JSON", GUILayout.Width(68f))) ImportPresetJson();
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        // ────────────────────── 3 级目录容器 ──────────────────────

        private bool BeginLevel1(int idx, int modifiedCount)
        {
            bool hasFilter = !string.IsNullOrWhiteSpace(_searchFilter);
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            bool open = hasFilter || _l1Expanded[idx];
            string arrow = open ? "▼" : "▶";
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = idx == 0 ? new Color(0.55f, 0.85f, 0.62f)
                : idx == 1 ? new Color(0.58f, 0.78f, 0.96f)
                : idx == 2 ? new Color(0.76f, 0.70f, 0.96f)
                : new Color(0.80f, 0.80f, 0.80f);
            if (GUILayout.Button($"{arrow} {Level1Titles[idx]}", EditorStyles.boldLabel, GUILayout.Height(22f)) && !hasFilter)
            {
                _l1Expanded[idx] = !_l1Expanded[idx];
                open = _l1Expanded[idx];
            }
            GUI.backgroundColor = prevBg;

            Color prevContent = GUI.contentColor;
            if (modifiedCount > 0) GUI.contentColor = new Color(1.0f, 0.82f, 0.38f);
            GUILayout.Label($"已改 {modifiedCount} 项", EditorStyles.miniLabel, GUILayout.Width(64f));
            GUI.contentColor = prevContent;
            EditorGUILayout.EndHorizontal();

            if (!open) return false;
            EditorGUI.indentLevel++;
            return true;
        }

        private static void EndLevel1()
        {
            EditorGUI.indentLevel--;
            EditorGUILayout.Space(4f);
        }

        private bool BeginLevel2(int groupIdx, int modifiedCount)
        {
            bool hasFilter = !string.IsNullOrWhiteSpace(_searchFilter);
            bool open = hasFilter || _l2Expanded[groupIdx];

            EditorGUILayout.BeginHorizontal();
            if (hasFilter)
            {
                EditorGUILayout.LabelField($"▸ {Level2Titles[groupIdx]}", EditorStyles.boldLabel);
            }
            else
            {
                _l2Expanded[groupIdx] = EditorGUILayout.Foldout(_l2Expanded[groupIdx], Level2Titles[groupIdx], true, EditorStyles.foldoutHeader);
                open = _l2Expanded[groupIdx];
            }

            Color prevContent = GUI.contentColor;
            if (modifiedCount > 0) GUI.contentColor = new Color(1.0f, 0.82f, 0.38f);
            GUILayout.Label($"已改 {modifiedCount} 项", EditorStyles.miniLabel, GUILayout.Width(60f));
            GUI.contentColor = prevContent;

            using (new EditorGUI.DisabledScope(modifiedCount == 0))
            {
                if (GUILayout.Button("还原此组", EditorStyles.miniButton, GUILayout.Width(58f)))
                {
                    ResetGroupToFactory(groupIdx);
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!open) return false;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            return true;
        }

        private static void EndLevel2()
        {
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(2f);
        }

        // ────────────────────── 14 个二级分组内容 ──────────────────────

        private void DrawGroup0_GrassDistanceScale(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("缩放参考距离(m)", "在这个距离内保持草叶原本粗细与高度", ref _profile.GrassDistRefM, d.GrassDistRefM, 5f, 60f, "即时 0ms", ref live);
            EcoFloat("草叶基础宽度倍率", "近景草叶默认宽窄倍率", ref _profile.GrassWidthBaseScale, d.GrassWidthBaseScale, 0.3f, 2.5f, "即时 0ms", ref live);
            EcoFloat("远景变宽速率(每10m)", "距离每增加 10 米草叶略微变宽，已联动屏幕最小像素宽度保底、拖动即时生效", ref _profile.GrassWidthDistRate, d.GrassWidthDistRate, -0.5f, 1.0f, "即时 0ms", ref live);
            EcoFloat("草叶宽度最小下限", "防止草叶缩得过细导致闪烁或断线", ref _profile.GrassWidthMinScale, d.GrassWidthMinScale, 0.2f, 2.0f, "即时 0ms", ref live);
            EcoFloat("草叶宽度最大上限", "防止极远处的草叶变宽成粗条块", ref _profile.GrassWidthMaxScale, d.GrassWidthMaxScale, 0.5f, 6.0f, "即时 0ms", ref live);
            EcoFloat("草叶基础高度倍率", "近景草叶默认高矮倍率", ref _profile.GrassHeightBaseScale, d.GrassHeightBaseScale, 0.3f, 2.5f, "即时 0ms", ref live);
            EcoFloat("远景高度变化率(每10m)", "负数表示远景草略微矮化融地，正数表示增高", ref _profile.GrassHeightDistRate, d.GrassHeightDistRate, -0.5f, 1.0f, "即时 0ms", ref live);
            EcoFloat("草叶高度最小下限", "防止草叶在过渡前就提前消失", ref _profile.GrassHeightMinScale, d.GrassHeightMinScale, 0.1f, 2.0f, "即时 0ms", ref live);
            EcoFloat("草叶高度最大上限", "限制远景草最高放大倍率", ref _profile.GrassHeightMaxScale, d.GrassHeightMaxScale, 0.5f, 4.0f, "即时 0ms", ref live);
        }

        private void DrawGroup1_GrassEcoAndWind(ref bool live, ref bool tile, ref bool regen)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("镜头近景密草加密倍率", "控制前景草海蓬松加密程度", ref _profile.GrassRing0DensityMult, d.GrassRing0DensityMult, 1.00f, 5.00f, "瓦片", ref tile);
            EcoFloatBoth("近景高密草环半径(m)", "高密草海距离相机焦点的半径", ref _profile.GrassRing0RadiusM, d.GrassRing0RadiusM, 24.0f, 60.0f, "即时+瓦片", ref live, ref tile);
            EcoFloatBoth("中景过渡草环半径(m)", "中景草海过渡半径（自动大于近景半径 +12m）", ref _profile.GrassRing1RadiusM, d.GrassRing1RadiusM, 55.0f, 100.0f, "即时+瓦片", ref live, ref tile);
            EcoFloat("高草与野麦穗占比", "深绿/橄榄/自然麦金/古铜褐高草混合占比", ref _profile.WildWheatRatio, d.WildWheatRatio, 0.00f, 0.28f, "瓦片", ref tile);
            EcoFloat("水岸与古河槽莎草密度", "河缘与废弃古河槽深绿高莎草密度倍率", ref _profile.RiparianSedgeDensity, d.RiparianSedgeDensity, 0.00f, 2.20f, "瓦片", ref tile);
            EcoFloat("细碎野花点缀占比", "林缘与岩石周围克制小花漂带占比", ref _profile.WildflowerDriftDensity, d.WildflowerDriftDensity, 0.00f, 0.12f, "瓦片", ref tile, 0.00f, 0.05f, "高于 5% 容易显得繁杂花哨");
            EcoFloat("林缘高草与野花倍率", "树冠外缘生态跃迁增幅", ref _profile.EcotoneForbBoost, d.EcotoneForbBoost, 0.80f, 2.20f, "瓦片", ref tile);
            EcoFloat("巨岩背阴护卫草高度倍率", "紧贴巨岩背阴侧的护卫草增高倍率", ref _profile.NurseRockHeightBoost, d.NurseRockHeightBoost, 1.00f, 2.10f, "瓦片", ref tile);
            EcoFloatBoth("盛行风向角(度)", "统一驱动草浪、流动云影、飘叶与旗形树倾角", ref _profile.PrevailingWindYawDeg, d.PrevailingWindYawDeg, 0.0f, 360.0f, "即时+重建", ref live, ref regen);
            EcoFloat("平时微风草叶倾角", "没有强阵风时草地保持的轻微顺风斜度", ref _profile.WindBaseLean, d.WindBaseLean, 0.00f, 0.65f, "即时 0ms", ref live);
            EcoFloat("阵风吹倒强度", "一阵风扫过时草浪和树梢俯伏的幅度", ref _profile.WindGustStrength, d.WindGustStrength, 0.00f, 1.50f, "即时 0ms", ref live);
            EcoFloat("阵风推进速度(m/s)", "草浪一阵阵向前滚过去的速度", ref _profile.WindGustSpeed, d.WindGustSpeed, 0.50f, 10.00f, "即时 0ms", ref live);
            EcoFloat("片区风向最大偏转角(度)", "控制不同草片倒向差异，限制 70° 防顶牛", ref _profile.WindMaxDeflectDeg, d.WindMaxDeflectDeg, 15.0f, 70.0f, "即时 0ms", ref live);
            EcoFloat("主风向缓慢变化速度", "整体风向随时间来回摆动的快慢", ref _profile.WindDriftSpeed, d.WindDriftSpeed, 0.005f, 0.25f, "即时 0ms", ref live);
            EcoFloat("飘落树叶与花瓣数量", "镜头周围随风飞舞的落叶和花瓣密度", ref _profile.AmbientLeavesDensity, d.AmbientLeavesDensity, 0.00f, 2.00f, "即时 0ms", ref live);
            EcoFloat("滚动风滚草数量", "开阔草原顺风滚动的干草球密度", ref _profile.AmbientTumbleweedDensity, d.AmbientTumbleweedDensity, 0.00f, 2.00f, "即时 0ms", ref live);
            EcoFloat("风吹麦浪波峰透光", "草海迎风波峰暖金透光提亮强度", ref _profile.GrassWaveSSS, d.GrassWaveSSS, 0.00f, 0.80f, "即时 0ms", ref live);
            EcoFloat("草地风梳流场梳理强度", "无风时也保留顺滑梳理的麦浪纹理感", ref _profile.GrassFlowStrength, d.GrassFlowStrength, 0.00f, 1.50f, "即时 0ms", ref live);
            EcoFloat("草地风梳流场跨度(m)", "单道顺风梳理丝带的横向跨度大小", ref _profile.GrassFlowScaleM, d.GrassFlowScaleM, 8.0f, 60.0f, "即时 0ms", ref live);
            EcoFloat("风梳亮脊与暗缝反差", "草叶汇集亮脊与露根暗缝的立体层次", ref _profile.GrassRidgeContrast, d.GrassRidgeContrast, 0.00f, 1.20f, "即时 0ms", ref live);
            EcoFloat("阵风湍流波带尺度(m)", "大阵风连绵扫过草海时的波带宽度", ref _profile.GrassTurbulenceScaleM, d.GrassTurbulenceScaleM, 10.0f, 80.0f, "即时 0ms", ref live);
            EcoFloat("阳光草尖丝绸高光强度", "草尖随风泛起的暖橄榄金丝绸亮带强度", ref _profile.GrassSilkSpecStrength, d.GrassSilkSpecStrength, 0.00f, 1.80f, "即时 0ms", ref live, 0.00f, 1.00f, "建议保持不超过 1.0，过高会压低机甲辨识度");
            EcoFloat("天光冷青丝绒反光强度", "草叶压弯朝向天空时的冷青丝绒反光", ref _profile.GrassSkySheenStrength, d.GrassSkySheenStrength, 0.00f, 1.20f, "即时 0ms", ref live);
        }

        private void DrawGroup2_WaterFullSuite(ref bool live, ref bool waterDirty)
        {
            var ed = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("浅滩水底日光焦散（全局联动）", "浅水鹅卵石底的日光折射水波光斑强度", ref _profile.WaterCausticsIntensity, ed.WaterCausticsIntensity, 0.00f, 0.90f, "即时 0ms", ref live);

            if (_waterProfile == null)
            {
                EditorGUILayout.HelpBox("未找到水体参数档案（planet_earth_water_profile.asset），可在顶部手动指定。", MessageType.Info);
                return;
            }

            var wd = TerrainTuningFactoryDefaults.Water;
            EditorGUILayout.Space(2f);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("水面风格：", GUILayout.Width(64f));
            if (GUILayout.Button($"物理清溪{(_waterProfile.StyleMode == WaterStyleMode.PhysicalRealisticStream ? " ✓" : "")}"))
                ApplyWaterPreset(WaterStyleMode.PhysicalRealisticStream, "物理清溪与深海");
            if (GUILayout.Button($"自然河谷{(_waterProfile.StyleMode == WaterStyleMode.LegacyRiverEnhanced ? " ✓" : "")}"))
                ApplyWaterPreset(WaterStyleMode.LegacyRiverEnhanced, "老版自然河谷加强");
            if (GUILayout.Button($"清澈玻璃{(_waterProfile.StyleMode == WaterStyleMode.CrystalClearNew ? " ✓" : "")}"))
                ApplyWaterPreset(WaterStyleMode.CrystalClearNew, "新版清澈玻璃水");
            if (GUILayout.Button($"原始柔和{(_waterProfile.StyleMode == WaterStyleMode.LegacyRiverOriginal ? " ✓" : "")}"))
                ApplyWaterPreset(WaterStyleMode.LegacyRiverOriginal, "老版原始柔和");
            EditorGUILayout.EndHorizontal();

            WaterFloat("清澈度模式倾向", "0=自然河谷，1=晶莹浅青", ref _waterProfile.ClarityMode01, wd.ClarityMode01, 0f, 1f, ref waterDirty);

            WaterToggle("浅水波模拟与流固耦合", "船首波纹与涉水尾迹实时计算", ref _waterProfile.EnableDynamicInteract, wd.EnableDynamicInteract, ref waterDirty);
            WaterToggle("正向光路追踪焦散", "水底真实聚焦光网", ref _waterProfile.EnableForwardCaustics, wd.EnableForwardCaustics, ref waterDirty);
            WaterToggle("精确双偏振反射", "俯视通透、斜看镜面倒影", ref _waterProfile.EnableDielectricFresnel, wd.EnableDielectricFresnel, ref waterDirty);
            WaterToggle("半水/水下镜头效果", "镜头贴水时呈现弯月面折射", ref _waterProfile.EnableSubmergeLens, wd.EnableSubmergeLens, ref waterDirty);
            WaterToggle("立体波浪与自动细化", "近景水面起伏与细密网格", ref _waterProfile.EnableGerstnerAndTess, wd.EnableGerstnerAndTess, ref waterDirty);
            WaterToggle("高清波纹法线混合", "双层细腻水纹细节", ref _waterProfile.EnableWaveNormalMap, wd.EnableWaveNormalMap, ref waterDirty);
            WaterToggle("折射深度防重影保护", "防止岸石和荷叶边缘重影", ref _waterProfile.EnableRefractionDepthGuard, wd.EnableRefractionDepthGuard, ref waterDirty);

            WaterFloat("三频流动毛细波强度", "水面高频细碎微涟漪", ref _waterProfile.CapillaryWaveStrength, wd.CapillaryWaveStrength, 0f, 1.5f, ref waterDirty);
            WaterFloat("岸石湿润清漆水膜", "水线暗化与湿润反光水膜", ref _waterProfile.ShoreWetClearcoatStrength, wd.ShoreWetClearcoatStrength, 0f, 1.5f, ref waterDirty);
            WaterFloat("立体波浪振幅倍率", "整体浪高倍率", ref _waterProfile.WaveAmplitudeMul, wd.WaveAmplitudeMul, 0f, 2f, ref waterDirty);
            WaterFloat("波纹清晰度倍率", "法线起伏强弱", ref _waterProfile.WaveNormalMul, wd.WaveNormalMul, 0f, 2f, ref waterDirty);
            WaterFloat("太阳波光亮度", "日光在水面上的闪烁高光强度", ref _waterProfile.SpecIntensity, wd.SpecIntensity, 0f, 4f, ref waterDirty);
            WaterFloat("浪尖细碎水花强度", "浪峰白沫出现力度", ref _waterProfile.CrestFoamStrength, wd.CrestFoamStrength, 0f, 1.2f, ref waterDirty);
            WaterFloat("浪尖透光感", "薄浪迎光青绿通透散射", ref _waterProfile.CrestSSSStrength, wd.CrestSSSStrength, 0f, 1.5f, ref waterDirty);
            WaterFloat("水流速度倍率", "整体流速与波形前进速度", ref _waterProfile.FlowSpeedMul, wd.FlowSpeedMul, 0f, 2.5f, ref waterDirty);
            WaterFloat("顺流细水丝清晰度", "沿着水流拉丝的细长泡沫纹", ref _waterProfile.FlowStreakStrength, wd.FlowStreakStrength, 0f, 1.5f, ref waterDirty);
            WaterFloat("岸边微沫宽度(m)", "贴岸白色微沫扩散宽度", ref _waterProfile.ShoreFoamWidth, wd.ShoreFoamWidth, 0.05f, 1.2f, ref waterDirty);
            WaterFloat("岸边微沫强度", "岸线白沫显眼程度", ref _waterProfile.ShoreFoamStrength, wd.ShoreFoamStrength, 0f, 1.5f, ref waterDirty);
            WaterFloat("拍岸水花强度", "浅水浪潮拍打岸边泡沫力度", ref _waterProfile.SwashFoamIntensity, wd.SwashFoamIntensity, 0f, 1.5f, ref waterDirty);
            WaterFloat("石头下游气泡丝强度", "水流绕过石头后的尾迹气泡", ref _waterProfile.ObstacleWakeStrength, wd.ObstacleWakeStrength, 0f, 1.8f, ref waterDirty);
            WaterFloat("深水光吸收程度", "越大深处变暗越快", ref _waterProfile.AbsorptionCoeff, wd.AbsorptionCoeff, 0.1f, 2f, ref waterDirty);
            WaterFloat("滞水浑浊层次", "静水区微黄浑浊质感", ref _waterProfile.TurbidityStrength, wd.TurbidityStrength, 0f, 1f, ref waterDirty);
            WaterFloat("水面浮藻膜", "缓水区域薄薄绿藻覆盖度", ref _waterProfile.AlgaeStrength, wd.AlgaeStrength, 0f, 1f, ref waterDirty);
            WaterFloat("正向水底焦散强度", "水体材质自带的水底聚焦光网强度", ref _waterProfile.CausticsIntensity, wd.CausticsIntensity, 0f, 1.8f, ref waterDirty);
            WaterFloat("视深折射扭曲幅度", "透过水面看水底的折射偏移", ref _waterProfile.RefractionStrength, wd.RefractionStrength, 0f, 0.06f, ref waterDirty);

            _showAdvancedWaterDetails = EditorGUILayout.Foldout(_showAdvancedWaterDetails, "展开水体精细波形与色值（进阶）", true);
            if (_showAdvancedWaterDetails)
            {
                WaterFloat("立体波浪基础振幅", "单波基础高度(m)", ref _waterProfile.GerstnerAmplitude, wd.GerstnerAmplitude, 0f, 0.35f, ref waterDirty);
                WaterFloat("波峰尖锐度", "浪峰陡峭程度", ref _waterProfile.GerstnerSteepness, wd.GerstnerSteepness, 0f, 0.8f, ref waterDirty);
                WaterFloat("主波长(m)", "波浪之间的平均距离", ref _waterProfile.GerstnerWavelength, wd.GerstnerWavelength, 1.5f, 16f, ref waterDirty);
                WaterFloat("波浪传播速度", "立体波浪前进速度", ref _waterProfile.GerstnerSpeed, wd.GerstnerSpeed, 0f, 3f, ref waterDirty);
                WaterFloat("主波纹法线强度", "第一层大波纹法线强弱", ref _waterProfile.WaveNormalStrengthA, wd.WaveNormalStrengthA, 0f, 2f, ref waterDirty);
                WaterFloat("次波纹法线强度", "第二层细波纹法线强弱", ref _waterProfile.WaveNormalStrengthB, wd.WaveNormalStrengthB, 0f, 2f, ref waterDirty);
                WaterFloat("主波纹平铺密度", "第一层波纹缩放密度", ref _waterProfile.WaveNormalTilingA, wd.WaveNormalTilingA, 0.02f, 1f, ref waterDirty);
                WaterFloat("次波纹平铺密度", "第二层波纹缩放密度", ref _waterProfile.WaveNormalTilingB, wd.WaveNormalTilingB, 0.05f, 2f, ref waterDirty);
                WaterFloat("基础水波缩放", "程序水波整体尺度", ref _waterProfile.WaveScale, wd.WaveScale, 0.1f, 3f, ref waterDirty);
                WaterFloat("基础水波强度", "程序水波法线强度", ref _waterProfile.WaveNormalStrength, wd.WaveNormalStrength, 0f, 2f, ref waterDirty);
                WaterFloat("微观水纹缩放", "近距离细碎波纹尺度", ref _waterProfile.WaveMicroScale, wd.WaveMicroScale, 0.5f, 8f, ref waterDirty);
                WaterFloat("微观水纹强度", "近距离细碎波纹强度", ref _waterProfile.WaveMicroStrength, wd.WaveMicroStrength, 0f, 2f, ref waterDirty);
                WaterFloat("近景网格细化上限", "水面细分最大倍数", ref _waterProfile.TessMaxFactor, wd.TessMaxFactor, 1f, 12f, ref waterDirty);
                WaterFloat("水流法线流动速度", "纹理随水流推进速度", ref _waterProfile.WaveSpeed, wd.WaveSpeed, 0f, 3f, ref waterDirty);
                WaterFloat("水流方向法线缩放", "顺流波纹拉伸比例", ref _waterProfile.FlowNormalScale, wd.FlowNormalScale, 0.5f, 5f, ref waterDirty);
                WaterFloat("拍岸浪推进速度", "岸边浪花来回拍打速度", ref _waterProfile.SwashWaveSpeed, wd.SwashWaveSpeed, 0.2f, 4f, ref waterDirty);
                WaterFloat("岸边湿带宽度(m)", "贴水岩石变湿范围", ref _waterProfile.WetBandWidth, wd.WetBandWidth, 0f, 1.2f, ref waterDirty);
                WaterFloat("岸边湿带压暗度", "湿润岸石变暗程度", ref _waterProfile.WetBandDarken, wd.WetBandDarken, 0f, 0.6f, ref waterDirty);
                WaterFloat("浪尖起沫门槛", "越高越只在最尖浪顶出白沫", ref _waterProfile.CrestFoamThreshold, wd.CrestFoamThreshold, 0f, 1f, ref waterDirty);
                WaterFloat("浅水透底深度(m)", "此深度以内保持清澈可见底石", ref _waterProfile.ShoreTransparentDepth, wd.ShoreTransparentDepth, 0.1f, 2.5f, ref waterDirty);
                WaterFloat("焦散彩虹色散", "极细微的光线色散分离", ref _waterProfile.CausticsChromatic, wd.CausticsChromatic, 0f, 0.04f, ref waterDirty);
                WaterFloat("镜面粗糙度", "越小倒影与高光越锐利", ref _waterProfile.SpecRoughness, wd.SpecRoughness, 0.01f, 0.25f, ref waterDirty);

                WaterColor("浅水通透色", "浅滩区域水色", ref _waterProfile.ShallowColor, wd.ShallowColor, ref waterDirty);
                WaterColor("深水本色", "深水区域水色", ref _waterProfile.DeepColor, wd.DeepColor, ref waterDirty);
                WaterColor("岸边泡沫色", "白沫颜色与不透明度", ref _waterProfile.ShoreFoamColor, wd.ShoreFoamColor, ref waterDirty);
                WaterColor("浪尖透光色", "薄浪迎光散射色", ref _waterProfile.CrestSSSColor, wd.CrestSSSColor, ref waterDirty);
                WaterColor("浑浊浅水色", "滞水区浅处色调", ref _waterProfile.TurbidShallowColor, wd.TurbidShallowColor, ref waterDirty);
                WaterColor("浑浊深水色", "滞水区深处色调", ref _waterProfile.TurbidDeepColor, wd.TurbidDeepColor, ref waterDirty);
                WaterColor("浮藻颜色", "水面薄藻色调", ref _waterProfile.AlgaeMatColor, wd.AlgaeMatColor, ref waterDirty);
            }
        }

        private void DrawGroup3_MountainGeologySnow(ref bool live, ref bool tile, ref bool regen)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("谷底最大土层深度(m)", "谷底最深可堆积土层厚度", ref _profile.SoilMaxDepthM, d.SoilMaxDepthM, 0.80f, 2.60f, "需点重建", ref regen);
            EcoFloat("裸岩露头土深门禁(m)", "低于此土深强制无草露岩", ref _profile.SoilBareCutoffM, d.SoilBareCutoffM, 0.04f, 0.30f, "需点重建", ref regen, 0.08f, 0.18f, "建议保持 0.08~0.18m");
            EcoFloat("阔叶大树最低土深(m)", "大树扎根所需的最低土深", ref _profile.SoilTreeMinDepthM, d.SoilTreeMinDepthM, 0.20f, 0.80f, "需点重建", ref regen, 0.35f, 0.60f, "过低会在陡峭岩壁长出大树");
            EcoFloat("陡坡土层流失速率", "越大山肩越容易变薄露岩", ref _profile.SoilSlopeDecayLambda, d.SoilSlopeDecayLambda, 1.20f, 4.50f, "需点重建", ref regen);
            EcoFloat("凸肩剥蚀/凹洼积土对比度", "山肩减薄、洼地增厚的对比强度", ref _profile.SoilCurvWeight, d.SoilCurvWeight, 0.15f, 1.00f, "需点重建", ref regen);
            EcoFloatBoth("草原裸斑出现阈值", "越低草原露出的无草裸土斑块越多", ref _profile.BarePatchThreshold, d.BarePatchThreshold, 0.30f, 0.85f, "即时+瓦片", ref live, ref tile);
            EcoFloat("裸斑边缘锯齿锐度", "越小边缘越干脆利落", ref _profile.BareEdgeSharpness, d.BareEdgeSharpness, 0.04f, 0.22f, "即时 0ms", ref live);
            EcoFloat("裸斑碎石与母子岩密度", "陡肩裸斑碎石簇与顺坡扇尾碎石数量", ref _profile.ScreeClusterDensity, d.ScreeClusterDensity, 0.00f, 2.50f, "瓦片", ref tile);
            EcoFloat("高山积雪起始高度(m)", "高于此海拔的山坡与峰脊开始自然积雪", ref _profile.AlpineSnowLineY, d.AlpineSnowLineY, 10.0f, 75.0f, "即时 0ms", ref live);
            EcoFloat("陡壁露岩坡度门槛", "比此更陡的绝壁留出冷灰岩石，不积厚雪", ref _profile.AlpineSnowSlopeMax, d.AlpineSnowSlopeMax, 0.15f, 0.95f, "即时 0ms", ref live);
            EcoFloat("高山积雪浓厚程度", "调节山顶积雪覆盖的明亮干净程度", ref _profile.AlpineSnowStrength, d.AlpineSnowStrength, 0.00f, 1.00f, "即时 0ms", ref live);
            EcoFloat("岩壁棱角切面立体感", "加强高山岩石的锐利折面和明暗交界", ref _profile.AlpineRockFacetStrength, d.AlpineRockFacetStrength, 0.00f, 1.00f, "即时 0ms", ref live);
            EcoFloatBoth("高山雪线绝生海拔(m)", "高于此海拔禁生草、绿灌木、藤蔓与杂物", ref _profile.SnowlineNoFloraY, d.SnowlineNoFloraY, 9.5f, 15.0f, "瓦片+重建", ref tile, ref regen, 10.5f, 14.0f, "过高会让雪顶长草或插栅栏");
            EcoFloat("陡岩禁生坡度阈值(度)", "比此更陡的裸岩面禁止一切立式植物", ref _profile.SteepRockNoFloraSlopeDeg, d.SteepRockNoFloraSlopeDeg, 26.0f, 45.0f, "瓦片", ref tile, 28.0f, 40.0f, "过高会让绝壁长出小灌木");
            EcoFloat("尖山包棱角岩块包覆密度", "尖峰棱角岩块与碎石扇叠搭密度", ref _profile.CragArmorClusterDensity, d.CragArmorClusterDensity, 0.30f, 1.60f, "需点重建", ref regen);
            EcoFloat("山体起伏浮雕增强倍率", "温和增强山坡法线和岩壁折面立体感", ref _profile.MountainReliefBoost, d.MountainReliefBoost, 0.3f, 2.5f, "即时 0ms", ref live);
        }

        private void DrawGroup4_TreesShrubsScale(ref bool live, ref bool tile, ref bool regen)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("树木整体缩放倍率", "全局统一放大或缩小树木尺寸（即时生效）", ref _profile.TreeGlobalScaleMult, d.TreeGlobalScaleMult, 0.4f, 2.2f, "即时 0ms", ref live);
            EcoFloat("岩石整体缩放倍率", "全局缩放岩石尺寸（不影响建筑遗迹）", ref _profile.RockGlobalScaleMult, d.RockGlobalScaleMult, 0.4f, 2.2f, "即时 0ms", ref live);
            EcoFloat("林团网格间距(m)", "越小树林团块越密集，越大草原越开阔", ref _profile.CopseGridSizeM, d.CopseGridSizeM, 24.0f, 64.0f, "需点重建", ref regen);
            EcoFloat("草原树林团块总体密度", "整体增减树林团块出现概率", ref _profile.CopseDensityScale, d.CopseDensityScale, 0.00f, 2.20f, "需点重建", ref regen);
            EcoInt("单团块最大树木株数", "每个自然树林团块最多容纳株数", ref _profile.CopseMaxTrees, d.CopseMaxTrees, 3, 18, "需点重建", ref regen);
            EcoFloat("自疏树冠排斥系数", "控制相邻大树间距，防止树冠糊成一团", ref _profile.SelfThinningExclK, d.SelfThinningExclK, 0.65f, 1.15f, "需点重建", ref regen, 0.80f, 1.10f, "低于 0.80 容易导致树冠穿透重叠");
            EcoFloat("中心老巨树核心圈比例", "决定团块内高大老树占比半径", ref _profile.AgeCohortCoreRatio, d.AgeCohortCoreRatio, 0.15f, 0.50f, "需点重建", ref regen);
            EcoFloat("外圈幼树基础缩放比例", "控制团块最外缘幼树与灌丛高度", ref _profile.SaplingOuterScale, d.SaplingOuterScale, 0.28f, 0.65f, "需点重建", ref regen);
            EcoFloat("林团高度三级离散差", "主/次/幼三级高矮错落对比", ref _profile.ForestTierHeightSpread, d.ForestTierHeightSpread, 0.10f, 0.40f, "需点重建", ref regen);
            EcoFloat("林缘灌木裙覆盖率", "林团面向草坡外圈灌木裙覆盖弧长比例", ref _profile.ForestEdgeShrubSkirtRatio, d.ForestEdgeShrubSkirtRatio, 0.20f, 0.85f, "瓦片", ref tile);
            EcoFloat("河岸垂柳生态位权重", "提高后河岸湿润走廊垂枝柳更丰茂", ref _profile.RiparianWillowWeight, d.RiparianWillowWeight, 0.00f, 2.00f, "需点重建", ref regen);
            EcoFloat("阶地白桦生态位权重", "提高后林缘与路旁白桦树更突出", ref _profile.BirchPioneerWeight, d.BirchPioneerWeight, 0.00f, 2.00f, "需点重建", ref regen);
            EcoFloat("高坡苍松生态位权重", "提高后高阶地与阳坡苍松占比增加", ref _profile.UplandPineWeight, d.UplandPineWeight, 0.00f, 2.00f, "需点重建", ref regen);
            EcoFloat("树下主草稀疏抑草率", "默认保留斑驳稀疏矮草，不剃成死秃盘", ref _profile.CanopyGrassSuppressMax, d.CanopyGrassSuppressMax, 0.25f, 0.95f, "瓦片", ref tile);
            EcoFloat("落叶带外扩冠径倍数", "树下暗土落叶圈相对树冠半径大小", ref _profile.CanopyDriplineExpand, d.CanopyDriplineExpand, 0.85f, 1.45f, "需点重建", ref regen);
            EcoFloat("树下枯叶腐殖土强度", "树冠下方枯叶暗土层浓淡", ref _profile.UnderstoryLitterGain, d.UnderstoryLitterGain, 0.20f, 1.80f, "即时 0ms", ref live);
            EcoFloat("树下背阴青苔浓度", "树下北坡与高湿侧青苔浓度", ref _profile.UnderstoryMossBoost, d.UnderstoryMossBoost, 0.00f, 1.00f, "即时 0ms", ref live);
            EcoFloat("树冠下地表柔暗阴影", "林下地面环境压暗系数（越低越阴凉）", ref _profile.UnderstoryAO, d.UnderstoryAO, 0.62f, 0.96f, "即时 0ms", ref live);
            EcoFloat("老林倒木与枯立木占比", "成熟老林中自然倒伏苔藓倒木比例", ref _profile.DeadwoodRatio, d.DeadwoodRatio, 0.00f, 0.18f, "需点重建", ref regen);
            EcoFloat("倒木顶面青苔披覆强度", "倒木朝上受湿面的青苔覆绿程度", ref _profile.NurseLogMossWeight, d.NurseLogMossWeight, 0.00f, 1.00f, "即时 0ms", ref live);
            EcoFloat("树冠法线柔化度", "低值保真实枝叶立体明暗，拒绝球面气球", ref _profile.CanopyNormalSmooth, d.CanopyNormalSmooth, 0.00f, 0.95f, "即时 0ms", ref live);
            EcoFloat("树冠受光边缘透光感", "斜阳穿透枝叶边缘的暖光透感强度", ref _profile.CanopySSSStrength, d.CanopySSSStrength, 0.00f, 1.00f, "即时 0ms", ref live);
        }

        private void DrawGroup5_GroundRoadsComposition(ref bool live, ref bool tile, ref bool regen)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("地表贴图世界平铺缩放", "越小纹理越舒展，越大重复纹路越细密", ref _profile.GroundWorldTileScale, d.GroundWorldTileScale, 0.05f, 1.0f, "即时 0ms", ref live);
            EcoFloatBoth("开阔地目标留白比例", "保持开阔草原通透清爽，把细节聚到边缘角落", ref _profile.OpenMeadowWhitespaceRatio, d.OpenMeadowWhitespaceRatio, 0.50f, 0.90f, "瓦片+重建", ref tile, ref regen);
            EcoFloat("道具向边缘锚点聚拢强度", "林缘/路弯/岩脚/水湾集中摆放非草道具", ref _profile.EdgeAnchorClustering, d.EdgeAnchorClustering, 0.20f, 1.00f, "瓦片", ref tile);
            EcoFloat("外弯掏蚀下游滞后比", "外弯最大冲刷点相对几何弯顶向下游偏移比", ref _profile.MeanderLagRatio, d.MeanderLagRatio, 0.05f, 0.45f, "需点重建", ref regen, 0.15f, 0.35f, "建议保持 0.15~0.35");
            EcoFloat("外弯触发陡坎曲率阈值", "越接近 0 触发内凹悬挑陡坎的岸段越多", ref _profile.CutbankMinBendCurv, d.CutbankMinBendCurv, -0.50f, -0.10f, "需点重建", ref regen);
            EcoFloat("悬挑草唇下内凹阴影深度", "草皮悬挑下方掏蚀暗腔的压暗系数", ref _profile.CutbankCavityAO, d.CutbankCavityAO, 0.15f, 0.60f, "即时 0ms", ref live);
            EcoFloat("陡坎崖脚毛细湿润上升(m)", "河水浸润陡坎底部的高度", ref _profile.CutbankWetRiseM, d.CutbankWetRiseM, 0.15f, 1.20f, "即时 0ms", ref live);
            EcoFloat("陡坎顶灌木与垂藤遮缝率", "遮盖陡坎刀切上沿的比例", ref _profile.CutbankTopHideRatio, d.CutbankTopHideRatio, 0.20f, 0.80f, "瓦片", ref tile);
            EcoFloat("陡坎脚滚石与碎石裙密度", "陡坎坡脚半埋滚石与碎石裙密度", ref _profile.CutbankBaseRubbleDensity, d.CutbankBaseRubbleDensity, 0.30f, 1.80f, "瓦片", ref tile);
            EcoFloat("陡坎材质去黄压暗系数", "降低土黄饱和度，消除刺眼亮黄", ref _profile.CutbankSaturationScale, d.CutbankSaturationScale, 0.45f, 1.20f, "即时 0ms", ref live);
            EcoFloat("陡坎背阴最低环境光底线", "抬升陡坎背阴天光底线，消灭死黑炭条", ref _profile.CutbankMinAmbientFloor, d.CutbankMinAmbientFloor, 0.25f, 0.72f, "即时 0ms", ref live);
            EcoFloatBoth("砾石洲顺流尖长比", "越大沙洲越细长尖锐", ref _profile.BarAnisoRatio, d.BarAnisoRatio, 2.00f, 6.50f, "即时+重建", ref live, ref regen, 3.0f, 5.5f, "低于 2.5 容易退化成圆形沙包");
            EcoFloatBoth("砾石洲顺流尺度频率", "单个辫状砾石洲纵向长度尺度", ref _profile.BarFlowFreqAlong, d.BarFlowFreqAlong, 0.03f, 0.14f, "即时+重建", ref live, ref regen);
            EcoFloatBoth("活水河床零草高差红线(m)", "高于水面不足此值强制不长草", ref _profile.ActiveBedNoGrassHandM, d.ActiveBedNoGrassHandM, 0.05f, 0.35f, "瓦片+重建", ref tile, ref regen, 0.12f, 0.25f, "低于 0.12m 可能出现河水里长草");
            EcoFloat("岸线湿润带压暗系数", "贴水湿润岸带反照率压暗比例", ref _profile.ShoreWetDarken, d.ShoreWetDarken, 0.42f, 0.85f, "即时 0ms", ref live);
            EcoFloat("岸线湿润带水光光滑度", "湿润鹅卵石与泥滩的反光光泽度", ref _profile.ShoreWetSmoothness, d.ShoreWetSmoothness, 0.45f, 0.95f, "即时 0ms", ref live);
            EcoFloatBoth("车辙半轮距(m)", "双道车辙距路中线的半距", ref _profile.RoadHalfGaugeM, d.RoadHalfGaugeM, 0.55f, 0.95f, "即时+重建", ref live, ref regen, 0.72f, 0.82f, "标准轮距推荐 0.72~0.82m");
            EcoFloatBoth("单条车辙半宽(m)", "单道轮辙粗细与中央草脊宽度", ref _profile.RoadRutHalfWidthM, d.RoadRutHalfWidthM, 0.12f, 0.30f, "即时+重建", ref live, ref regen);
            EcoFloatBoth("废弃车辙留存显隐度", "越低旧路越若隐若现融入草海", ref _profile.RoadBasePersist, d.RoadBasePersist, 0.10f, 1.00f, "即时+瓦片", ref live, ref tile);
            EcoFloat("车辙边缘杂草侵入(m)", "野草从边缘啃蚀车辙的碎裂幅度", ref _profile.RoadGrassEncroachM, d.RoadGrassEncroachM, 0.02f, 0.24f, "即时 0ms", ref live);
            EcoFloat("车辙底压实土抑草率", "轮辙槽内部压实土对长草的抑制程度", ref _profile.RoadRutGrassSuppress, d.RoadRutGrassSuppress, 0.30f, 0.98f, "瓦片", ref tile);
            EcoFloat("人类离开年数（返野演替）", "控制林草演替与荒路吞没程度", ref _profile.WorldAbandonYears, d.WorldAbandonYears, 15.0f, 150.0f, "需点重建", ref regen);
            EcoFloat("残桥与废墟青苔覆盖度", "旧混凝土与石桥表面青苔覆层强度", ref _profile.RuinMossStrength, d.RuinMossStrength, 0.00f, 1.00f, "即时 0ms", ref live);
            EcoInt("岩石群最少贴身子岩数", "每块主岩强制搭配的咬合子岩数量", ref _profile.RockClusterMinChildren, d.RockClusterMinChildren, 1, 4, "瓦片", ref tile);
            EcoFloatBoth("岩石距道路中心额外净距(m)", "防止岩石卡进车辙或侵占路面", ref _profile.RockRoadClearanceM, d.RockRoadClearanceM, 0.50f, 2.00f, "瓦片+重建", ref tile, ref regen, 0.70f, 1.60f, "低于 0.7m 可能导致石头擦边车辙");
            EcoFloat("河岸挺水植物覆盖占比", "留出干净卵石与湿砂透气岸线", ref _profile.BankFloraClusterCoverage, d.BankFloraClusterCoverage, 0.15f, 0.70f, "瓦片", ref tile);
            EcoFloat("芦苇羽穗去荧光饱和上限", "压住羽穗饱和度，拒绝荧光亮黄", ref _profile.ReedPlumeMaxSat, d.ReedPlumeMaxSat, 0.18f, 0.55f, "即时 0ms", ref live, 0.18f, 0.42f, "高于 0.42 羽穗会显得发亮荧光");
            EcoFloat("路弯桥头故事配景稀疏度", "残栅栏/矮石墙/路标断续点缀稀疏度", ref _profile.RoadsideStoryDensity, d.RoadsideStoryDensity, 0.00f, 1.50f, "瓦片", ref tile);
            EcoFloat("裸斑去正圆破碎度", "增强域扭曲与尖角锐化，消除圆形白秃盘", ref _profile.BarePatchBreakupStrength, d.BarePatchBreakupStrength, 0.20f, 0.85f, "即时 0ms", ref live);
            EcoFloatBoth("轮廓概括度（细腻↔清爽）", "0=写实细腻质感，1=清爽大块面", ref _profile.StylizedSilhouetteSimplify, d.StylizedSilhouetteSimplify, 0.00f, 1.00f, "即时+瓦片", ref live, ref tile);
        }

        private void DrawGroup6_LightingAtmoPost(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("全局画面饱和度", "后处理自然色彩饱和度微调", ref _profile.PostSaturation, d.PostSaturation, -6.0f, 12.0f, "即时 0ms", ref live, -3.0f, 4.0f, "过高容易变成卡通艳绿");
            EcoFloat("全局画面明暗对比度", "拉实树影与草坡层次", ref _profile.PostContrast, d.PostContrast, 4.0f, 18.0f, "即时 0ms", ref live);
            EcoFloat("晴朗暖阳主光强度", "日光主方向光亮度", ref _profile.SunIntensity, d.SunIntensity, 1.80f, 4.00f, "即时 0ms", ref live, 2.20f, 3.20f, "过高会让草地过曝");
            EcoFloat("阴影冷青天光偏色", "克制天光冷色补光，防止阴影洗白", ref _profile.ShadowBlueShift, d.ShadowBlueShift, 0.00f, 1.20f, "即时 0ms", ref live);
            EcoFloat("自然远雾起雾距离(m)", "远景空气透视薄霭起始距离", ref _profile.DayFogStartM, d.DayFogStartM, 60.0f, 260.0f, "即时 0ms", ref live);
            EcoFloat("画面整体曝光微调", "控制整张画面的明暗基准", ref _profile.PostExposure, d.PostExposure, -1.00f, 1.00f, "即时 0ms", ref live);
            EcoFloat("水面与反光柔和光晕", "高阈值轻度光晕，提亮水面波光", ref _profile.PostBloomIntensity, d.PostBloomIntensity, 0.00f, 0.80f, "即时 0ms", ref live);
            EcoFloat("画面四角柔和暗角", "轻微收暗四角让视线聚焦中央", ref _profile.PostVignetteIntensity, d.PostVignetteIntensity, 0.00f, 0.45f, "即时 0ms", ref live);
            EcoFloat("山谷低雾消散快慢", "越大低谷空气薄雾消散越快", ref _profile.HeightFogFalloff, d.HeightFogFalloff, 0.002f, 0.080f, "即时 0ms", ref live);
            EcoFloat("山谷低雾最浓比例", "远处河谷底部轻雾遮挡程度", ref _profile.HeightFogMaxOpacity, d.HeightFogMaxOpacity, 0.00f, 0.90f, "即时 0ms", ref live);
            EcoFloat("地面流动云影压暗强度", "白天飘过草原的流动云影对比度", ref _profile.CloudShadowStrength, d.CloudShadowStrength, 0.00f, 0.65f, "即时 0ms", ref live);
            EcoFloat("地面流动云影直径(m)", "每朵云影投射在地面上的跨度", ref _profile.CloudScaleM, d.CloudScaleM, 120.0f, 450.0f, "即时 0ms", ref live);
        }

        private void DrawGroup7_GrassAquaticMinorFade(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("草海开始淡出高度(m)", "镜头升高到此离地高度，草海开始平滑变稀压低", ref _profile.GrassFadeStartAglM, d.GrassFadeStartAglM, 15f, 120f, "即时 0ms", ref live);
            EcoFloat("草海完全融地高度(m)", "达到此高度草海完全融进地表贴图", ref _profile.GrassFadeEndAglM, d.GrassFadeEndAglM, 40f, 240f, "即时 0ms", ref live);
            EcoFloat("水生植物开始淡出高度(m)", "荷叶与芦苇开始平滑压低淡出", ref _profile.AquaticFadeStartAglM, d.AquaticFadeStartAglM, 15f, 120f, "即时 0ms", ref live);
            EcoFloat("水生植物完全淡出高度(m)", "水生植物完全隐没的离地高度", ref _profile.AquaticFadeEndAglM, d.AquaticFadeEndAglM, 35f, 200f, "即时 0ms", ref live);
            EcoFloat("小摆件/灌木开始淡出(m)", "碎石、灌木与小故事道具开始淡出", ref _profile.MinorPropFadeStartAglM, d.MinorPropFadeStartAglM, 20f, 160f, "即时 0ms", ref live);
            EcoFloat("小摆件/灌木完全淡出(m)", "小摆件完全淡出的离地高度", ref _profile.MinorPropFadeEndAglM, d.MinorPropFadeEndAglM, 50f, 260f, "即时 0ms", ref live);
        }

        private void DrawGroup8_TreeAndMajorFade(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("立体树→远树开始过渡(m)", "开始互补交叉溶解为远景树代理的高度", ref _profile.TreeImpostorStartAglM, d.TreeImpostorStartAglM, 30f, 200f, "即时 0ms", ref live);
            EcoFloat("完全切为远景树高度(m)", "立体树完全交棒给远景树的高度", ref _profile.TreeImpostorEndAglM, d.TreeImpostorEndAglM, 60f, 300f, "即时 0ms", ref live);
            EcoFloat("远景树开始终隐融地(m)", "远景树开始慢慢压低融进森林底色", ref _profile.TreeFadeStartAglM, d.TreeFadeStartAglM, 80f, 360f, "即时 0ms", ref live);
            EcoFloat("远景树完全融地高度(m)", "树木完全交还给地表贴图的高度", ref _profile.TreeFadeEndAglM, d.TreeFadeEndAglM, 140f, 560f, "即时 0ms", ref live);
            EcoFloat("巨岩/陡坎开始淡出(m)", "大块岩石与陡坎开始平滑淡出", ref _profile.MajorPropFadeStartAglM, d.MajorPropFadeStartAglM, 100f, 400f, "即时 0ms", ref live);
            EcoFloat("巨岩/陡坎完全淡出(m)", "大块岩石与陡坎完全融地的高度", ref _profile.MajorPropFadeEndAglM, d.MajorPropFadeEndAglM, 180f, 620f, "即时 0ms", ref live);
        }

        private void DrawGroup9_WaterAndGroundFade(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("水面开始转远景高度(m)", "水面从精细波浪平滑过渡到柔和水面", ref _profile.WaterFarBlendStartAglM, d.WaterFarBlendStartAglM, 25f, 180f, "即时 0ms", ref live);
            EcoFloat("水面完全远景柔和高度(m)", "达到此高度水面完全变为柔和远景水面", ref _profile.WaterFarBlendEndAglM, d.WaterFarBlendEndAglM, 60f, 320f, "即时 0ms", ref live);
            EcoFloat("地表近景细节淡出倍率", "控制草土碎纹随镜头拉远退场的快慢", ref _profile.GroundDetailFadeScale, d.GroundDetailFadeScale, 0.3f, 2.5f, "即时 0ms", ref live);
            EcoFloat("地表远景大脉络混合强度", "拉远后大尺度植被与土壤明暗分布混合力度", ref _profile.GroundMacroBlendStrength, d.GroundMacroBlendStrength, 0.0f, 1.0f, "即时 0ms", ref live);
            EcoFloat("地表近景微观颗粒倍率", "贴近地面时泥土与碎草的细腻颗粒感", ref _profile.GroundMicroGrainScale, d.GroundMicroGrainScale, 0.2f, 2.5f, "即时 0ms", ref live);
        }

        private void DrawGroup10_CurvatureAndGlobeBlend(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("地面开始弯曲高度(m)", "镜头拉高到此高度，大地边缘开始轻微向下弯曲", ref _profile.PlanetCurvatureStartAglM, d.PlanetCurvatureStartAglM, 30f, 260f, "即时 0ms", ref live);
            EcoFloat("地面完全贴合球面高度(m)", "达到此高度弯曲程度达 100%", ref _profile.PlanetCurvatureFullAglM, d.PlanetCurvatureFullAglM, 200f, 800f, "即时 0ms", ref live);
            EcoFloat("球面视觉弯曲半径(m)", "越小弧度越明显，越大地面越平缓（安全下限 150m）", ref _profile.PlanetCurvatureRadiusM, d.PlanetCurvatureRadiusM, 150f, 2000f, "即时 0ms", ref live);
            EcoFloat("地表→星球开始融接(m)", "弯曲大地开始与 3D 星球无缝交叉融合", ref _profile.GroundToGlobeBlendStartAglM, d.GroundToGlobeBlendStartAglM, 140f, 520f, "即时 0ms", ref live);
            EcoFloat("完全切为 3D 星球高度(m)", "地面完全退场、呈现完整高清星球", ref _profile.GroundToGlobeBlendEndAglM, d.GroundToGlobeBlendEndAglM, 260f, 900f, "即时 0ms", ref live);
        }

        private void DrawGroup14_RealPlanetCore(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("真 3D 星球半径(m)", "真3D星球半径(米)，默认1200m", ref _profile.RealPlanetRadiusM, d.RealPlanetRadiusM, 600f, 3000f, "即时 0ms", ref live);
            EcoFloat("球面四叉树细分精细度", "球面四叉树动态细分精细度倍率", ref _profile.RealPlanetLodDetail, d.RealPlanetLodDetail, 0.6f, 1.6f, "即时 0ms", ref live);
            EcoFloat("稀疏云壳悬浮高度(m)", "稀疏飘浮云壳悬浮于海平面上方高度(米)", ref _profile.RealPlanetCloudAltitudeM, d.RealPlanetCloudAltitudeM, 80f, 420f, "即时 0ms", ref live);
        }

        private void DrawGroup11_SparseCloudLayer(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("稀疏云层开始显现(m)", "进入高空后稀疏飘浮云层缓缓浮现", ref _profile.SparseCloudMinAglM, d.SparseCloudMinAglM, 80f, 400f, "即时 0ms", ref live);
            EcoFloat("稀疏云层淡出隐没(m)", "飞入外太空后穿云层缓缓隐没", ref _profile.SparseCloudMaxAglM, d.SparseCloudMaxAglM, 300f, 900f, "即时 0ms", ref live);
            EcoFloat("云层不透明度（透隙）", "硬上限 0.65，保证永远能透过云隙看见大地", ref _profile.SparseCloudDensity, d.SparseCloudDensity, 0.0f, 0.65f, "即时 0ms", ref live);
            EcoFloat("云层覆盖率", "云朵占天空面积的比例", ref _profile.SparseCloudCoverage, d.SparseCloudCoverage, 0.05f, 0.85f, "即时 0ms", ref live);
            EcoFloat("云朵边缘柔和度", "越大云边越松软轻盈", ref _profile.SparseCloudSoftness, d.SparseCloudSoftness, 0.10f, 1.0f, "即时 0ms", ref live);
            EcoFloat("云层飘移速度", "云朵随风缓慢流动的速度", ref _profile.SparseCloudDriftSpeed, d.SparseCloudDriftSpeed, 0.0f, 0.08f, "即时 0ms", ref live);
        }

        private void DrawGroup12_OrbitalCloudShell(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("云壳悬浮高度比例", "云层高出星球表面的厚度占半径比例", ref _profile.OrbitalCloudAltitudeRatio, d.OrbitalCloudAltitudeRatio, 0.008f, 0.09f, "即时 0ms", ref live);
            EcoFloat("星球云层覆盖率", "保留晴朗云隙以便看清大陆与海洋", ref _profile.OrbitalCloudCoverage, d.OrbitalCloudCoverage, 0.05f, 0.85f, "即时 0ms", ref live);
            EcoFloat("气旋云带涡旋强度", "风带拉伸与台风涡旋曲线感", ref _profile.OrbitalCloudSwirlStrength, d.OrbitalCloudSwirlStrength, 0.0f, 1.5f, "即时 0ms", ref live);
            EcoFloat("云影投射偏移强度", "高悬云层在下方海陆投出的立体阴影深浅", ref _profile.OrbitalCloudShadowStrength, d.OrbitalCloudShadowStrength, 0.0f, 0.8f, "即时 0ms", ref live);
        }

        private void DrawGroup13_OrbitalSurfaceAndAtmo(ref bool live)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            EcoFloat("高清卫星微地貌细节", "增加大陆高原、森林与沙岸的微细节锐度", ref _profile.OrbitalDetailStrength, d.OrbitalDetailStrength, 0.0f, 1.5f, "即时 0ms", ref live);
            EcoFloat("山脉立体浮雕强度", "斜阳照射下星球山脉和峡谷的凹凸感", ref _profile.OrbitalMountainRelief, d.OrbitalMountainRelief, 0.0f, 1.8f, "即时 0ms", ref live);
            EcoFloat("近海浅青大陆架提亮", "海岸线周围深海到浅青碧蓝的层次过渡", ref _profile.OrbitalOceanShallowBoost, d.OrbitalOceanShallowBoost, 0.0f, 1.5f, "即时 0ms", ref live);
            EcoFloat("海洋阳光镜面反光", "太空视角下海面克制的阳光反射亮带", ref _profile.OrbitalOceanSpecStrength, d.OrbitalOceanSpecStrength, 0.0f, 2.0f, "即时 0ms", ref live);
            EcoFloat("天蓝大气光晕强度", "星球外圈通透的天蓝色辉光亮度", ref _profile.OrbitalAtmoIntensity, d.OrbitalAtmoIntensity, 0.0f, 2.5f, "即时 0ms", ref live);
            EcoFloat("大气光晕壳厚度比例", "外圈蔚蓝空气层的相对厚度", ref _profile.OrbitalAtmoThickness, d.OrbitalAtmoThickness, 0.015f, 0.16f, "即时 0ms", ref live);
            EcoFloat("大气边缘锐度", "越高蓝光越贴合星球边缘、更精致通透", ref _profile.OrbitalAtmoFresnelPower, d.OrbitalAtmoFresnelPower, 1.2f, 7.0f, "即时 0ms", ref live);
            EcoFloat("陆地自然色彩饱和度", "调节星球表面植被与荒漠色彩鲜活度", ref _profile.OrbitalLandSaturation, d.OrbitalLandSaturation, 0.4f, 1.8f, "即时 0ms", ref live);
        }

        private void DrawExtensionSections()
        {
            var sections = TerrainBiomeTuningRegistry.Sections;
            if (sections == null || sections.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    "这里预留给未来的新地貌与异星地形（例如：荒漠沙丘、冰原冻土、火山熔岩、外星菌海等）。\n" +
                    "后续只需实现 ITerrainBiomeTuningSection 接口并调用 TerrainBiomeTuningRegistry.RegisterSection(...)，" +
                    "新地形的参数组就会自动挂载到此处，无需改动本调参台主界面。",
                    MessageType.Info);
                return;
            }

            for (int i = 0; i < sections.Count; i++)
            {
                ITerrainBiomeTuningSection sec = sections[i];
                if (sec == null) continue;
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label(sec.DisplayTitle, EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                GUILayout.Label($"已改 {sec.ModifiedCount} 项", EditorStyles.miniLabel, GUILayout.Width(60f));
                using (new EditorGUI.DisabledScope(sec.ModifiedCount == 0))
                {
                    if (GUILayout.Button("还原此段", EditorStyles.miniButton, GUILayout.Width(60f)))
                    {
                        sec.ResetSectionToFactory();
                    }
                }
                EditorGUILayout.EndHorizontal();
                if (!string.IsNullOrEmpty(sec.Subtitle))
                {
                    EditorGUILayout.LabelField(sec.Subtitle, EditorStyles.wordWrappedMiniLabel);
                }
                sec.DrawSection(_drawContext);
                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(2f);
            }
        }

        // ────────────────────── 单条控件快捷包装 ──────────────────────

        private void EcoFloat(
            string label, string tooltip, ref float value, float factoryDefault,
            float min, float max, string modeTag, ref bool dirtyFlag,
            float guardMin = float.NegativeInfinity, float guardMax = float.PositiveInfinity, string guardTip = null)
        {
            if (_drawContext.DrawFloatSlider(_profile, label, tooltip, ref value, factoryDefault, min, max, modeTag, out _, guardMin, guardMax, guardTip))
            {
                dirtyFlag = true;
            }
        }

        private void EcoFloatBoth(
            string label, string tooltip, ref float value, float factoryDefault,
            float min, float max, string modeTag, ref bool dirtyA, ref bool dirtyB,
            float guardMin = float.NegativeInfinity, float guardMax = float.PositiveInfinity, string guardTip = null)
        {
            if (_drawContext.DrawFloatSlider(_profile, label, tooltip, ref value, factoryDefault, min, max, modeTag, out _, guardMin, guardMax, guardTip))
            {
                dirtyA = true;
                dirtyB = true;
            }
        }

        private void EcoInt(
            string label, string tooltip, ref int value, int factoryDefault,
            int min, int max, string modeTag, ref bool dirtyFlag)
        {
            if (_drawContext.DrawIntSlider(_profile, label, tooltip, ref value, factoryDefault, min, max, modeTag, out _))
            {
                dirtyFlag = true;
            }
        }

        private void WaterFloat(
            string label, string tooltip, ref float value, float factoryDefault,
            float min, float max, ref bool dirtyFlag)
        {
            if (_drawContext.DrawFloatSlider(_waterProfile, label, tooltip, ref value, factoryDefault, min, max, "即时水体", out _))
            {
                dirtyFlag = true;
            }
        }

        private void WaterToggle(
            string label, string tooltip, ref bool value, bool factoryDefault, ref bool dirtyFlag)
        {
            if (_drawContext.DrawToggle(_waterProfile, label, tooltip, ref value, factoryDefault, "即时水体"))
            {
                dirtyFlag = true;
            }
        }

        private void WaterColor(
            string label, string tooltip, ref Color value, Color factoryDefault, ref bool dirtyFlag)
        {
            if (_drawContext.DrawColor(_waterProfile, label, tooltip, ref value, factoryDefault, "即时水体"))
            {
                dirtyFlag = true;
            }
        }

        // ────────────────────── 改动应用与防抖自动保存 ──────────────────────

        private void ApplyEcologyChanges(bool live, bool tile, bool regen)
        {
            _profile.ClampAll();
            EditorUtility.SetDirty(_profile);
            _profile.ApplyToRuntime(notifyLive: live || tile || regen, notifyTiles: tile);
            if (regen) _pendingTerrainRegen = true;
            _dirtyEcoAsset = true;
            _lastDirtyTime = EditorApplication.timeSinceStartup;
            SceneView.RepaintAll();
            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            EditorApplication.QueuePlayerLoopUpdate();
        }

        private void MarkWaterChanged()
        {
            if (_waterProfile == null) return;
            _waterProfile.EnableLiveOverride = true;
            _waterProfile.ApplyLiveShaderGlobals();
            EditorUtility.SetDirty(_waterProfile);
            _dirtyWaterAsset = true;
            if (_waterMaterial != null)
            {
                _waterProfile.ApplyToMaterial(_waterMaterial);
                EditorUtility.SetDirty(_waterMaterial);
                _dirtyWaterMatAsset = true;
            }
            _lastDirtyTime = EditorApplication.timeSinceStartup;
            SceneView.RepaintAll();
            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            EditorApplication.QueuePlayerLoopUpdate();
        }

        private void FlushPendingAutoSave(bool silent)
        {
            bool savedAny = false;
            if (_dirtyEcoAsset && _profile != null)
            {
                EditorUtility.SetDirty(_profile);
                AssetDatabase.SaveAssetIfDirty(_profile);
                _dirtyEcoAsset = false;
                savedAny = true;
            }
            if (_dirtyWaterAsset && _waterProfile != null)
            {
                EditorUtility.SetDirty(_waterProfile);
                AssetDatabase.SaveAssetIfDirty(_waterProfile);
                _dirtyWaterAsset = false;
                savedAny = true;
            }
            if (_dirtyWaterMatAsset && _waterMaterial != null)
            {
                EditorUtility.SetDirty(_waterMaterial);
                AssetDatabase.SaveAssetIfDirty(_waterMaterial);
                _dirtyWaterMatAsset = false;
                savedAny = true;
            }
            if (savedAny && !silent)
            {
                SetStatus($"已自动保存 {DateTime.Now:HH:mm:ss}", MessageType.Info);
            }
        }

        // ────────────────────── 精确“已改 N 项”计数与分组/全部还原 ──────────────────────

        private int CountTotalModified()
        {
            int sum = 0;
            for (int i = 0; i < Level2Count; i++) sum += CountGroupModified(i);
            sum += CountLevel1Modified(3);
            return sum;
        }

        private int CountLevel1Modified(int l1Idx)
        {
            if (l1Idx == 0)
            {
                int sum = 0;
                for (int i = 0; i <= 6; i++) sum += CountGroupModified(i);
                return sum;
            }
            if (l1Idx == 1)
            {
                int sum = 0;
                for (int i = 7; i <= 10; i++) sum += CountGroupModified(i);
                return sum;
            }
            if (l1Idx == 2)
            {
                int sum = 0;
                for (int i = 11; i <= 14; i++) sum += CountGroupModified(i);
                return sum;
            }
            int extSum = 0;
            var sections = TerrainBiomeTuningRegistry.Sections;
            if (sections != null)
            {
                for (int i = 0; i < sections.Count; i++)
                {
                    if (sections[i] != null) extSum += sections[i].ModifiedCount;
                }
            }
            return extSum;
        }

        private int CountGroupModified(int g)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            int n = 0;
            switch (g)
            {
                case 0:
                    if (_profile == null) return 0;
                    if (M(_profile.GrassDistRefM, d.GrassDistRefM)) n++;
                    if (M(_profile.GrassWidthBaseScale, d.GrassWidthBaseScale)) n++;
                    if (M(_profile.GrassWidthDistRate, d.GrassWidthDistRate)) n++;
                    if (M(_profile.GrassWidthMinScale, d.GrassWidthMinScale)) n++;
                    if (M(_profile.GrassWidthMaxScale, d.GrassWidthMaxScale)) n++;
                    if (M(_profile.GrassHeightBaseScale, d.GrassHeightBaseScale)) n++;
                    if (M(_profile.GrassHeightDistRate, d.GrassHeightDistRate)) n++;
                    if (M(_profile.GrassHeightMinScale, d.GrassHeightMinScale)) n++;
                    if (M(_profile.GrassHeightMaxScale, d.GrassHeightMaxScale)) n++;
                    return n;
                case 1:
                    if (_profile == null) return 0;
                    if (M(_profile.GrassRing0DensityMult, d.GrassRing0DensityMult)) n++;
                    if (M(_profile.GrassRing0RadiusM, d.GrassRing0RadiusM)) n++;
                    if (M(_profile.GrassRing1RadiusM, d.GrassRing1RadiusM)) n++;
                    if (M(_profile.WildWheatRatio, d.WildWheatRatio)) n++;
                    if (M(_profile.RiparianSedgeDensity, d.RiparianSedgeDensity)) n++;
                    if (M(_profile.WildflowerDriftDensity, d.WildflowerDriftDensity)) n++;
                    if (M(_profile.EcotoneForbBoost, d.EcotoneForbBoost)) n++;
                    if (M(_profile.NurseRockHeightBoost, d.NurseRockHeightBoost)) n++;
                    if (M(_profile.PrevailingWindYawDeg, d.PrevailingWindYawDeg)) n++;
                    if (M(_profile.WindBaseLean, d.WindBaseLean)) n++;
                    if (M(_profile.WindGustStrength, d.WindGustStrength)) n++;
                    if (M(_profile.WindGustSpeed, d.WindGustSpeed)) n++;
                    if (M(_profile.WindMaxDeflectDeg, d.WindMaxDeflectDeg)) n++;
                    if (M(_profile.WindDriftSpeed, d.WindDriftSpeed)) n++;
                    if (M(_profile.AmbientLeavesDensity, d.AmbientLeavesDensity)) n++;
                    if (M(_profile.AmbientTumbleweedDensity, d.AmbientTumbleweedDensity)) n++;
                    if (M(_profile.GrassWaveSSS, d.GrassWaveSSS)) n++;
                    if (M(_profile.GrassFlowStrength, d.GrassFlowStrength)) n++;
                    if (M(_profile.GrassFlowScaleM, d.GrassFlowScaleM)) n++;
                    if (M(_profile.GrassRidgeContrast, d.GrassRidgeContrast)) n++;
                    if (M(_profile.GrassTurbulenceScaleM, d.GrassTurbulenceScaleM)) n++;
                    if (M(_profile.GrassSilkSpecStrength, d.GrassSilkSpecStrength)) n++;
                    if (M(_profile.GrassSkySheenStrength, d.GrassSkySheenStrength)) n++;
                    return n;
                case 2:
                    if (_profile != null && M(_profile.WaterCausticsIntensity, d.WaterCausticsIntensity)) n++;
                    if (_waterProfile != null)
                    {
                        var wd = TerrainTuningFactoryDefaults.Water;
                        if (TerrainTuningFactoryDefaults.IsModified(_waterProfile.StyleMode, wd.StyleMode)) n++;
                        if (M(_waterProfile.ClarityMode01, wd.ClarityMode01)) n++;
                        if (M(_waterProfile.EnableDynamicInteract, wd.EnableDynamicInteract)) n++;
                        if (M(_waterProfile.EnableForwardCaustics, wd.EnableForwardCaustics)) n++;
                        if (M(_waterProfile.EnableDielectricFresnel, wd.EnableDielectricFresnel)) n++;
                        if (M(_waterProfile.EnableSubmergeLens, wd.EnableSubmergeLens)) n++;
                        if (M(_waterProfile.EnableGerstnerAndTess, wd.EnableGerstnerAndTess)) n++;
                        if (M(_waterProfile.EnableWaveNormalMap, wd.EnableWaveNormalMap)) n++;
                        if (M(_waterProfile.EnableRefractionDepthGuard, wd.EnableRefractionDepthGuard)) n++;
                        if (M(_waterProfile.CapillaryWaveStrength, wd.CapillaryWaveStrength)) n++;
                        if (M(_waterProfile.ShoreWetClearcoatStrength, wd.ShoreWetClearcoatStrength)) n++;
                        if (M(_waterProfile.WaveAmplitudeMul, wd.WaveAmplitudeMul)) n++;
                        if (M(_waterProfile.WaveNormalMul, wd.WaveNormalMul)) n++;
                        if (M(_waterProfile.GerstnerAmplitude, wd.GerstnerAmplitude)) n++;
                        if (M(_waterProfile.GerstnerSteepness, wd.GerstnerSteepness)) n++;
                        if (M(_waterProfile.GerstnerWavelength, wd.GerstnerWavelength)) n++;
                        if (M(_waterProfile.GerstnerSpeed, wd.GerstnerSpeed)) n++;
                        if (M(_waterProfile.WaveNormalStrengthA, wd.WaveNormalStrengthA)) n++;
                        if (M(_waterProfile.WaveNormalStrengthB, wd.WaveNormalStrengthB)) n++;
                        if (M(_waterProfile.WaveNormalTilingA, wd.WaveNormalTilingA)) n++;
                        if (M(_waterProfile.WaveNormalTilingB, wd.WaveNormalTilingB)) n++;
                        if (M(_waterProfile.WaveScale, wd.WaveScale)) n++;
                        if (M(_waterProfile.WaveNormalStrength, wd.WaveNormalStrength)) n++;
                        if (M(_waterProfile.WaveMicroScale, wd.WaveMicroScale)) n++;
                        if (M(_waterProfile.WaveMicroStrength, wd.WaveMicroStrength)) n++;
                        if (M(_waterProfile.TessMaxFactor, wd.TessMaxFactor)) n++;
                        if (M(_waterProfile.FlowSpeedMul, wd.FlowSpeedMul)) n++;
                        if (M(_waterProfile.WaveSpeed, wd.WaveSpeed)) n++;
                        if (M(_waterProfile.FlowNormalScale, wd.FlowNormalScale)) n++;
                        if (M(_waterProfile.FlowStreakStrength, wd.FlowStreakStrength)) n++;
                        if (M(_waterProfile.ShoreFoamWidth, wd.ShoreFoamWidth)) n++;
                        if (M(_waterProfile.ShoreFoamStrength, wd.ShoreFoamStrength)) n++;
                        if (M(_waterProfile.SwashWaveSpeed, wd.SwashWaveSpeed)) n++;
                        if (M(_waterProfile.SwashFoamIntensity, wd.SwashFoamIntensity)) n++;
                        if (M(_waterProfile.ObstacleWakeStrength, wd.ObstacleWakeStrength)) n++;
                        if (M(_waterProfile.WetBandWidth, wd.WetBandWidth)) n++;
                        if (M(_waterProfile.WetBandDarken, wd.WetBandDarken)) n++;
                        if (M(_waterProfile.CrestFoamThreshold, wd.CrestFoamThreshold)) n++;
                        if (M(_waterProfile.CrestFoamStrength, wd.CrestFoamStrength)) n++;
                        if (M(_waterProfile.CrestSSSStrength, wd.CrestSSSStrength)) n++;
                        if (M(_waterProfile.AbsorptionCoeff, wd.AbsorptionCoeff)) n++;
                        if (M(_waterProfile.ShoreTransparentDepth, wd.ShoreTransparentDepth)) n++;
                        if (M(_waterProfile.TurbidityStrength, wd.TurbidityStrength)) n++;
                        if (M(_waterProfile.AlgaeStrength, wd.AlgaeStrength)) n++;
                        if (M(_waterProfile.CausticsIntensity, wd.CausticsIntensity)) n++;
                        if (M(_waterProfile.CausticsChromatic, wd.CausticsChromatic)) n++;
                        if (M(_waterProfile.SpecRoughness, wd.SpecRoughness)) n++;
                        if (M(_waterProfile.SpecIntensity, wd.SpecIntensity)) n++;
                        if (M(_waterProfile.RefractionStrength, wd.RefractionStrength)) n++;
                        if (M(_waterProfile.ShallowColor, wd.ShallowColor)) n++;
                        if (M(_waterProfile.DeepColor, wd.DeepColor)) n++;
                        if (M(_waterProfile.ShoreFoamColor, wd.ShoreFoamColor)) n++;
                        if (M(_waterProfile.CrestSSSColor, wd.CrestSSSColor)) n++;
                        if (M(_waterProfile.TurbidShallowColor, wd.TurbidShallowColor)) n++;
                        if (M(_waterProfile.TurbidDeepColor, wd.TurbidDeepColor)) n++;
                        if (M(_waterProfile.AlgaeMatColor, wd.AlgaeMatColor)) n++;
                    }
                    return n;
                case 3:
                    if (_profile == null) return 0;
                    if (M(_profile.SoilMaxDepthM, d.SoilMaxDepthM)) n++;
                    if (M(_profile.SoilBareCutoffM, d.SoilBareCutoffM)) n++;
                    if (M(_profile.SoilTreeMinDepthM, d.SoilTreeMinDepthM)) n++;
                    if (M(_profile.SoilSlopeDecayLambda, d.SoilSlopeDecayLambda)) n++;
                    if (M(_profile.SoilCurvWeight, d.SoilCurvWeight)) n++;
                    if (M(_profile.BarePatchThreshold, d.BarePatchThreshold)) n++;
                    if (M(_profile.BareEdgeSharpness, d.BareEdgeSharpness)) n++;
                    if (M(_profile.ScreeClusterDensity, d.ScreeClusterDensity)) n++;
                    if (M(_profile.AlpineSnowLineY, d.AlpineSnowLineY)) n++;
                    if (M(_profile.AlpineSnowSlopeMax, d.AlpineSnowSlopeMax)) n++;
                    if (M(_profile.AlpineSnowStrength, d.AlpineSnowStrength)) n++;
                    if (M(_profile.AlpineRockFacetStrength, d.AlpineRockFacetStrength)) n++;
                    if (M(_profile.SnowlineNoFloraY, d.SnowlineNoFloraY)) n++;
                    if (M(_profile.SteepRockNoFloraSlopeDeg, d.SteepRockNoFloraSlopeDeg)) n++;
                    if (M(_profile.CragArmorClusterDensity, d.CragArmorClusterDensity)) n++;
                    if (M(_profile.MountainReliefBoost, d.MountainReliefBoost)) n++;
                    return n;
                case 4:
                    if (_profile == null) return 0;
                    if (M(_profile.TreeGlobalScaleMult, d.TreeGlobalScaleMult)) n++;
                    if (M(_profile.RockGlobalScaleMult, d.RockGlobalScaleMult)) n++;
                    if (M(_profile.CopseGridSizeM, d.CopseGridSizeM)) n++;
                    if (M(_profile.CopseDensityScale, d.CopseDensityScale)) n++;
                    if (M(_profile.CopseMaxTrees, d.CopseMaxTrees)) n++;
                    if (M(_profile.SelfThinningExclK, d.SelfThinningExclK)) n++;
                    if (M(_profile.AgeCohortCoreRatio, d.AgeCohortCoreRatio)) n++;
                    if (M(_profile.SaplingOuterScale, d.SaplingOuterScale)) n++;
                    if (M(_profile.ForestTierHeightSpread, d.ForestTierHeightSpread)) n++;
                    if (M(_profile.ForestEdgeShrubSkirtRatio, d.ForestEdgeShrubSkirtRatio)) n++;
                    if (M(_profile.RiparianWillowWeight, d.RiparianWillowWeight)) n++;
                    if (M(_profile.BirchPioneerWeight, d.BirchPioneerWeight)) n++;
                    if (M(_profile.UplandPineWeight, d.UplandPineWeight)) n++;
                    if (M(_profile.CanopyGrassSuppressMax, d.CanopyGrassSuppressMax)) n++;
                    if (M(_profile.CanopyDriplineExpand, d.CanopyDriplineExpand)) n++;
                    if (M(_profile.UnderstoryLitterGain, d.UnderstoryLitterGain)) n++;
                    if (M(_profile.UnderstoryMossBoost, d.UnderstoryMossBoost)) n++;
                    if (M(_profile.UnderstoryAO, d.UnderstoryAO)) n++;
                    if (M(_profile.DeadwoodRatio, d.DeadwoodRatio)) n++;
                    if (M(_profile.NurseLogMossWeight, d.NurseLogMossWeight)) n++;
                    if (M(_profile.CanopyNormalSmooth, d.CanopyNormalSmooth)) n++;
                    if (M(_profile.CanopySSSStrength, d.CanopySSSStrength)) n++;
                    return n;
                case 5:
                    if (_profile == null) return 0;
                    if (M(_profile.GroundWorldTileScale, d.GroundWorldTileScale)) n++;
                    if (M(_profile.OpenMeadowWhitespaceRatio, d.OpenMeadowWhitespaceRatio)) n++;
                    if (M(_profile.EdgeAnchorClustering, d.EdgeAnchorClustering)) n++;
                    if (M(_profile.MeanderLagRatio, d.MeanderLagRatio)) n++;
                    if (M(_profile.CutbankMinBendCurv, d.CutbankMinBendCurv)) n++;
                    if (M(_profile.CutbankCavityAO, d.CutbankCavityAO)) n++;
                    if (M(_profile.CutbankWetRiseM, d.CutbankWetRiseM)) n++;
                    if (M(_profile.CutbankTopHideRatio, d.CutbankTopHideRatio)) n++;
                    if (M(_profile.CutbankBaseRubbleDensity, d.CutbankBaseRubbleDensity)) n++;
                    if (M(_profile.CutbankSaturationScale, d.CutbankSaturationScale)) n++;
                    if (M(_profile.CutbankMinAmbientFloor, d.CutbankMinAmbientFloor)) n++;
                    if (M(_profile.BarAnisoRatio, d.BarAnisoRatio)) n++;
                    if (M(_profile.BarFlowFreqAlong, d.BarFlowFreqAlong)) n++;
                    if (M(_profile.ActiveBedNoGrassHandM, d.ActiveBedNoGrassHandM)) n++;
                    if (M(_profile.ShoreWetDarken, d.ShoreWetDarken)) n++;
                    if (M(_profile.ShoreWetSmoothness, d.ShoreWetSmoothness)) n++;
                    if (M(_profile.RoadHalfGaugeM, d.RoadHalfGaugeM)) n++;
                    if (M(_profile.RoadRutHalfWidthM, d.RoadRutHalfWidthM)) n++;
                    if (M(_profile.RoadBasePersist, d.RoadBasePersist)) n++;
                    if (M(_profile.RoadGrassEncroachM, d.RoadGrassEncroachM)) n++;
                    if (M(_profile.RoadRutGrassSuppress, d.RoadRutGrassSuppress)) n++;
                    if (M(_profile.WorldAbandonYears, d.WorldAbandonYears)) n++;
                    if (M(_profile.RuinMossStrength, d.RuinMossStrength)) n++;
                    if (M(_profile.RockClusterMinChildren, d.RockClusterMinChildren)) n++;
                    if (M(_profile.RockRoadClearanceM, d.RockRoadClearanceM)) n++;
                    if (M(_profile.BankFloraClusterCoverage, d.BankFloraClusterCoverage)) n++;
                    if (M(_profile.ReedPlumeMaxSat, d.ReedPlumeMaxSat)) n++;
                    if (M(_profile.RoadsideStoryDensity, d.RoadsideStoryDensity)) n++;
                    if (M(_profile.BarePatchBreakupStrength, d.BarePatchBreakupStrength)) n++;
                    if (M(_profile.StylizedSilhouetteSimplify, d.StylizedSilhouetteSimplify)) n++;
                    return n;
                case 6:
                    if (_profile == null) return 0;
                    if (M(_profile.PostSaturation, d.PostSaturation)) n++;
                    if (M(_profile.PostContrast, d.PostContrast)) n++;
                    if (M(_profile.SunIntensity, d.SunIntensity)) n++;
                    if (M(_profile.ShadowBlueShift, d.ShadowBlueShift)) n++;
                    if (M(_profile.DayFogStartM, d.DayFogStartM)) n++;
                    if (M(_profile.PostExposure, d.PostExposure)) n++;
                    if (M(_profile.PostBloomIntensity, d.PostBloomIntensity)) n++;
                    if (M(_profile.PostVignetteIntensity, d.PostVignetteIntensity)) n++;
                    if (M(_profile.HeightFogFalloff, d.HeightFogFalloff)) n++;
                    if (M(_profile.HeightFogMaxOpacity, d.HeightFogMaxOpacity)) n++;
                    if (M(_profile.CloudShadowStrength, d.CloudShadowStrength)) n++;
                    if (M(_profile.CloudScaleM, d.CloudScaleM)) n++;
                    return n;
                case 7:
                    if (_profile == null) return 0;
                    if (M(_profile.GrassFadeStartAglM, d.GrassFadeStartAglM)) n++;
                    if (M(_profile.GrassFadeEndAglM, d.GrassFadeEndAglM)) n++;
                    if (M(_profile.AquaticFadeStartAglM, d.AquaticFadeStartAglM)) n++;
                    if (M(_profile.AquaticFadeEndAglM, d.AquaticFadeEndAglM)) n++;
                    if (M(_profile.MinorPropFadeStartAglM, d.MinorPropFadeStartAglM)) n++;
                    if (M(_profile.MinorPropFadeEndAglM, d.MinorPropFadeEndAglM)) n++;
                    return n;
                case 8:
                    if (_profile == null) return 0;
                    if (M(_profile.TreeImpostorStartAglM, d.TreeImpostorStartAglM)) n++;
                    if (M(_profile.TreeImpostorEndAglM, d.TreeImpostorEndAglM)) n++;
                    if (M(_profile.TreeFadeStartAglM, d.TreeFadeStartAglM)) n++;
                    if (M(_profile.TreeFadeEndAglM, d.TreeFadeEndAglM)) n++;
                    if (M(_profile.MajorPropFadeStartAglM, d.MajorPropFadeStartAglM)) n++;
                    if (M(_profile.MajorPropFadeEndAglM, d.MajorPropFadeEndAglM)) n++;
                    return n;
                case 9:
                    if (_profile == null) return 0;
                    if (M(_profile.WaterFarBlendStartAglM, d.WaterFarBlendStartAglM)) n++;
                    if (M(_profile.WaterFarBlendEndAglM, d.WaterFarBlendEndAglM)) n++;
                    if (M(_profile.GroundDetailFadeScale, d.GroundDetailFadeScale)) n++;
                    if (M(_profile.GroundMacroBlendStrength, d.GroundMacroBlendStrength)) n++;
                    if (M(_profile.GroundMicroGrainScale, d.GroundMicroGrainScale)) n++;
                    return n;
                case 10:
                    if (_profile == null) return 0;
                    if (M(_profile.PlanetCurvatureStartAglM, d.PlanetCurvatureStartAglM)) n++;
                    if (M(_profile.PlanetCurvatureFullAglM, d.PlanetCurvatureFullAglM)) n++;
                    if (M(_profile.PlanetCurvatureRadiusM, d.PlanetCurvatureRadiusM)) n++;
                    if (M(_profile.GroundToGlobeBlendStartAglM, d.GroundToGlobeBlendStartAglM)) n++;
                    if (M(_profile.GroundToGlobeBlendEndAglM, d.GroundToGlobeBlendEndAglM)) n++;
                    return n;
                case 11:
                    if (_profile == null) return 0;
                    if (M(_profile.SparseCloudMinAglM, d.SparseCloudMinAglM)) n++;
                    if (M(_profile.SparseCloudMaxAglM, d.SparseCloudMaxAglM)) n++;
                    if (M(_profile.SparseCloudDensity, d.SparseCloudDensity)) n++;
                    if (M(_profile.SparseCloudCoverage, d.SparseCloudCoverage)) n++;
                    if (M(_profile.SparseCloudSoftness, d.SparseCloudSoftness)) n++;
                    if (M(_profile.SparseCloudDriftSpeed, d.SparseCloudDriftSpeed)) n++;
                    return n;
                case 12:
                    if (_profile == null) return 0;
                    if (M(_profile.OrbitalCloudAltitudeRatio, d.OrbitalCloudAltitudeRatio)) n++;
                    if (M(_profile.OrbitalCloudCoverage, d.OrbitalCloudCoverage)) n++;
                    if (M(_profile.OrbitalCloudSwirlStrength, d.OrbitalCloudSwirlStrength)) n++;
                    if (M(_profile.OrbitalCloudShadowStrength, d.OrbitalCloudShadowStrength)) n++;
                    return n;
                case 13:
                    if (_profile == null) return 0;
                    if (M(_profile.OrbitalDetailStrength, d.OrbitalDetailStrength)) n++;
                    if (M(_profile.OrbitalMountainRelief, d.OrbitalMountainRelief)) n++;
                    if (M(_profile.OrbitalOceanShallowBoost, d.OrbitalOceanShallowBoost)) n++;
                    if (M(_profile.OrbitalOceanSpecStrength, d.OrbitalOceanSpecStrength)) n++;
                    if (M(_profile.OrbitalAtmoIntensity, d.OrbitalAtmoIntensity)) n++;
                    if (M(_profile.OrbitalAtmoThickness, d.OrbitalAtmoThickness)) n++;
                    if (M(_profile.OrbitalAtmoFresnelPower, d.OrbitalAtmoFresnelPower)) n++;
                    if (M(_profile.OrbitalLandSaturation, d.OrbitalLandSaturation)) n++;
                    return n;
                case 14:
                    if (_profile == null) return 0;
                    if (M(_profile.RealPlanetRadiusM, d.RealPlanetRadiusM)) n++;
                    if (M(_profile.RealPlanetLodDetail, d.RealPlanetLodDetail)) n++;
                    if (M(_profile.RealPlanetCloudAltitudeM, d.RealPlanetCloudAltitudeM)) n++;
                    return n;
                default:
                    return 0;
            }
        }

        private void ResetGroupToFactory(int g)
        {
            var d = TerrainTuningFactoryDefaults.Ecology;
            if (g != 2 && _profile == null) return;

            bool ecoTile = false;
            bool ecoRegen = false;
            if (g != 2) Undo.RecordObject(_profile, "还原分组：" + Level2Titles[g]);

            switch (g)
            {
                case 0:
                    _profile.GrassDistRefM = d.GrassDistRefM;
                    _profile.GrassWidthBaseScale = d.GrassWidthBaseScale;
                    _profile.GrassWidthDistRate = d.GrassWidthDistRate;
                    _profile.GrassWidthMinScale = d.GrassWidthMinScale;
                    _profile.GrassWidthMaxScale = d.GrassWidthMaxScale;
                    _profile.GrassHeightBaseScale = d.GrassHeightBaseScale;
                    _profile.GrassHeightDistRate = d.GrassHeightDistRate;
                    _profile.GrassHeightMinScale = d.GrassHeightMinScale;
                    _profile.GrassHeightMaxScale = d.GrassHeightMaxScale;
                    break;
                case 1:
                    _profile.GrassRing0DensityMult = d.GrassRing0DensityMult;
                    _profile.GrassRing0RadiusM = d.GrassRing0RadiusM;
                    _profile.GrassRing1RadiusM = d.GrassRing1RadiusM;
                    _profile.WildWheatRatio = d.WildWheatRatio;
                    _profile.RiparianSedgeDensity = d.RiparianSedgeDensity;
                    _profile.WildflowerDriftDensity = d.WildflowerDriftDensity;
                    _profile.EcotoneForbBoost = d.EcotoneForbBoost;
                    _profile.NurseRockHeightBoost = d.NurseRockHeightBoost;
                    _profile.PrevailingWindYawDeg = d.PrevailingWindYawDeg;
                    _profile.WindBaseLean = d.WindBaseLean;
                    _profile.WindGustStrength = d.WindGustStrength;
                    _profile.WindGustSpeed = d.WindGustSpeed;
                    _profile.WindMaxDeflectDeg = d.WindMaxDeflectDeg;
                    _profile.WindDriftSpeed = d.WindDriftSpeed;
                    _profile.AmbientLeavesDensity = d.AmbientLeavesDensity;
                    _profile.AmbientTumbleweedDensity = d.AmbientTumbleweedDensity;
                    _profile.GrassWaveSSS = d.GrassWaveSSS;
                    _profile.GrassFlowStrength = d.GrassFlowStrength;
                    _profile.GrassFlowScaleM = d.GrassFlowScaleM;
                    _profile.GrassRidgeContrast = d.GrassRidgeContrast;
                    _profile.GrassTurbulenceScaleM = d.GrassTurbulenceScaleM;
                    _profile.GrassSilkSpecStrength = d.GrassSilkSpecStrength;
                    _profile.GrassSkySheenStrength = d.GrassSkySheenStrength;
                    ecoTile = true;
                    ecoRegen = true;
                    break;
                case 2:
                    if (_profile != null)
                    {
                        Undo.RecordObject(_profile, "还原水体焦散联动");
                        _profile.WaterCausticsIntensity = d.WaterCausticsIntensity;
                        ApplyEcologyChanges(true, false, false);
                    }
                    if (_waterProfile != null)
                    {
                        Undo.RecordObject(_waterProfile, "还原水体出厂参数");
                        TerrainTuningFactoryDefaults.ApplyFactoryTo(_waterProfile);
                        _waterProfile.EnableLiveOverride = false;
                        TerrainWaterProfile.ClearLiveOverride();
                        if (_waterMaterial != null)
                        {
                            Undo.RecordObject(_waterMaterial, "还原水体材质");
                            _waterProfile.ApplyToMaterial(_waterMaterial);
                            EditorUtility.SetDirty(_waterMaterial);
                            _dirtyWaterMatAsset = true;
                        }
                        EditorUtility.SetDirty(_waterProfile);
                        _dirtyWaterAsset = true;
                        _lastDirtyTime = EditorApplication.timeSinceStartup;
                        SceneView.RepaintAll();
                    }
                    SetStatus($"已还原「{Level2Titles[g]}」为出厂默认。", MessageType.Info);
                    return;
                case 3:
                    _profile.SoilMaxDepthM = d.SoilMaxDepthM;
                    _profile.SoilBareCutoffM = d.SoilBareCutoffM;
                    _profile.SoilTreeMinDepthM = d.SoilTreeMinDepthM;
                    _profile.SoilSlopeDecayLambda = d.SoilSlopeDecayLambda;
                    _profile.SoilCurvWeight = d.SoilCurvWeight;
                    _profile.BarePatchThreshold = d.BarePatchThreshold;
                    _profile.BareEdgeSharpness = d.BareEdgeSharpness;
                    _profile.ScreeClusterDensity = d.ScreeClusterDensity;
                    _profile.AlpineSnowLineY = d.AlpineSnowLineY;
                    _profile.AlpineSnowSlopeMax = d.AlpineSnowSlopeMax;
                    _profile.AlpineSnowStrength = d.AlpineSnowStrength;
                    _profile.AlpineRockFacetStrength = d.AlpineRockFacetStrength;
                    _profile.SnowlineNoFloraY = d.SnowlineNoFloraY;
                    _profile.SteepRockNoFloraSlopeDeg = d.SteepRockNoFloraSlopeDeg;
                    _profile.CragArmorClusterDensity = d.CragArmorClusterDensity;
                    _profile.MountainReliefBoost = d.MountainReliefBoost;
                    ecoTile = true;
                    ecoRegen = true;
                    break;
                case 4:
                    _profile.TreeGlobalScaleMult = d.TreeGlobalScaleMult;
                    _profile.RockGlobalScaleMult = d.RockGlobalScaleMult;
                    _profile.CopseGridSizeM = d.CopseGridSizeM;
                    _profile.CopseDensityScale = d.CopseDensityScale;
                    _profile.CopseMaxTrees = d.CopseMaxTrees;
                    _profile.SelfThinningExclK = d.SelfThinningExclK;
                    _profile.AgeCohortCoreRatio = d.AgeCohortCoreRatio;
                    _profile.SaplingOuterScale = d.SaplingOuterScale;
                    _profile.ForestTierHeightSpread = d.ForestTierHeightSpread;
                    _profile.ForestEdgeShrubSkirtRatio = d.ForestEdgeShrubSkirtRatio;
                    _profile.RiparianWillowWeight = d.RiparianWillowWeight;
                    _profile.BirchPioneerWeight = d.BirchPioneerWeight;
                    _profile.UplandPineWeight = d.UplandPineWeight;
                    _profile.CanopyGrassSuppressMax = d.CanopyGrassSuppressMax;
                    _profile.CanopyDriplineExpand = d.CanopyDriplineExpand;
                    _profile.UnderstoryLitterGain = d.UnderstoryLitterGain;
                    _profile.UnderstoryMossBoost = d.UnderstoryMossBoost;
                    _profile.UnderstoryAO = d.UnderstoryAO;
                    _profile.DeadwoodRatio = d.DeadwoodRatio;
                    _profile.NurseLogMossWeight = d.NurseLogMossWeight;
                    _profile.CanopyNormalSmooth = d.CanopyNormalSmooth;
                    _profile.CanopySSSStrength = d.CanopySSSStrength;
                    ecoTile = true;
                    ecoRegen = true;
                    break;
                case 5:
                    _profile.GroundWorldTileScale = d.GroundWorldTileScale;
                    _profile.OpenMeadowWhitespaceRatio = d.OpenMeadowWhitespaceRatio;
                    _profile.EdgeAnchorClustering = d.EdgeAnchorClustering;
                    _profile.MeanderLagRatio = d.MeanderLagRatio;
                    _profile.CutbankMinBendCurv = d.CutbankMinBendCurv;
                    _profile.CutbankCavityAO = d.CutbankCavityAO;
                    _profile.CutbankWetRiseM = d.CutbankWetRiseM;
                    _profile.CutbankTopHideRatio = d.CutbankTopHideRatio;
                    _profile.CutbankBaseRubbleDensity = d.CutbankBaseRubbleDensity;
                    _profile.CutbankSaturationScale = d.CutbankSaturationScale;
                    _profile.CutbankMinAmbientFloor = d.CutbankMinAmbientFloor;
                    _profile.BarAnisoRatio = d.BarAnisoRatio;
                    _profile.BarFlowFreqAlong = d.BarFlowFreqAlong;
                    _profile.ActiveBedNoGrassHandM = d.ActiveBedNoGrassHandM;
                    _profile.ShoreWetDarken = d.ShoreWetDarken;
                    _profile.ShoreWetSmoothness = d.ShoreWetSmoothness;
                    _profile.RoadHalfGaugeM = d.RoadHalfGaugeM;
                    _profile.RoadRutHalfWidthM = d.RoadRutHalfWidthM;
                    _profile.RoadBasePersist = d.RoadBasePersist;
                    _profile.RoadGrassEncroachM = d.RoadGrassEncroachM;
                    _profile.RoadRutGrassSuppress = d.RoadRutGrassSuppress;
                    _profile.WorldAbandonYears = d.WorldAbandonYears;
                    _profile.RuinMossStrength = d.RuinMossStrength;
                    _profile.RockClusterMinChildren = d.RockClusterMinChildren;
                    _profile.RockRoadClearanceM = d.RockRoadClearanceM;
                    _profile.BankFloraClusterCoverage = d.BankFloraClusterCoverage;
                    _profile.ReedPlumeMaxSat = d.ReedPlumeMaxSat;
                    _profile.RoadsideStoryDensity = d.RoadsideStoryDensity;
                    _profile.BarePatchBreakupStrength = d.BarePatchBreakupStrength;
                    _profile.StylizedSilhouetteSimplify = d.StylizedSilhouetteSimplify;
                    ecoTile = true;
                    ecoRegen = true;
                    break;
                case 6:
                    _profile.PostSaturation = d.PostSaturation;
                    _profile.PostContrast = d.PostContrast;
                    _profile.SunIntensity = d.SunIntensity;
                    _profile.ShadowBlueShift = d.ShadowBlueShift;
                    _profile.DayFogStartM = d.DayFogStartM;
                    _profile.PostExposure = d.PostExposure;
                    _profile.PostBloomIntensity = d.PostBloomIntensity;
                    _profile.PostVignetteIntensity = d.PostVignetteIntensity;
                    _profile.HeightFogFalloff = d.HeightFogFalloff;
                    _profile.HeightFogMaxOpacity = d.HeightFogMaxOpacity;
                    _profile.CloudShadowStrength = d.CloudShadowStrength;
                    _profile.CloudScaleM = d.CloudScaleM;
                    break;
                case 7:
                    _profile.GrassFadeStartAglM = d.GrassFadeStartAglM;
                    _profile.GrassFadeEndAglM = d.GrassFadeEndAglM;
                    _profile.AquaticFadeStartAglM = d.AquaticFadeStartAglM;
                    _profile.AquaticFadeEndAglM = d.AquaticFadeEndAglM;
                    _profile.MinorPropFadeStartAglM = d.MinorPropFadeStartAglM;
                    _profile.MinorPropFadeEndAglM = d.MinorPropFadeEndAglM;
                    break;
                case 8:
                    _profile.TreeImpostorStartAglM = d.TreeImpostorStartAglM;
                    _profile.TreeImpostorEndAglM = d.TreeImpostorEndAglM;
                    _profile.TreeFadeStartAglM = d.TreeFadeStartAglM;
                    _profile.TreeFadeEndAglM = d.TreeFadeEndAglM;
                    _profile.MajorPropFadeStartAglM = d.MajorPropFadeStartAglM;
                    _profile.MajorPropFadeEndAglM = d.MajorPropFadeEndAglM;
                    break;
                case 9:
                    _profile.WaterFarBlendStartAglM = d.WaterFarBlendStartAglM;
                    _profile.WaterFarBlendEndAglM = d.WaterFarBlendEndAglM;
                    _profile.GroundDetailFadeScale = d.GroundDetailFadeScale;
                    _profile.GroundMacroBlendStrength = d.GroundMacroBlendStrength;
                    _profile.GroundMicroGrainScale = d.GroundMicroGrainScale;
                    break;
                case 10:
                    _profile.PlanetCurvatureStartAglM = d.PlanetCurvatureStartAglM;
                    _profile.PlanetCurvatureFullAglM = d.PlanetCurvatureFullAglM;
                    _profile.PlanetCurvatureRadiusM = d.PlanetCurvatureRadiusM;
                    _profile.GroundToGlobeBlendStartAglM = d.GroundToGlobeBlendStartAglM;
                    _profile.GroundToGlobeBlendEndAglM = d.GroundToGlobeBlendEndAglM;
                    break;
                case 11:
                    _profile.SparseCloudMinAglM = d.SparseCloudMinAglM;
                    _profile.SparseCloudMaxAglM = d.SparseCloudMaxAglM;
                    _profile.SparseCloudDensity = d.SparseCloudDensity;
                    _profile.SparseCloudCoverage = d.SparseCloudCoverage;
                    _profile.SparseCloudSoftness = d.SparseCloudSoftness;
                    _profile.SparseCloudDriftSpeed = d.SparseCloudDriftSpeed;
                    break;
                case 12:
                    _profile.OrbitalCloudAltitudeRatio = d.OrbitalCloudAltitudeRatio;
                    _profile.OrbitalCloudCoverage = d.OrbitalCloudCoverage;
                    _profile.OrbitalCloudSwirlStrength = d.OrbitalCloudSwirlStrength;
                    _profile.OrbitalCloudShadowStrength = d.OrbitalCloudShadowStrength;
                    break;
                case 13:
                    _profile.OrbitalDetailStrength = d.OrbitalDetailStrength;
                    _profile.OrbitalMountainRelief = d.OrbitalMountainRelief;
                    _profile.OrbitalOceanShallowBoost = d.OrbitalOceanShallowBoost;
                    _profile.OrbitalOceanSpecStrength = d.OrbitalOceanSpecStrength;
                    _profile.OrbitalAtmoIntensity = d.OrbitalAtmoIntensity;
                    _profile.OrbitalAtmoThickness = d.OrbitalAtmoThickness;
                    _profile.OrbitalAtmoFresnelPower = d.OrbitalAtmoFresnelPower;
                    _profile.OrbitalLandSaturation = d.OrbitalLandSaturation;
                    break;
                case 14:
                    _profile.RealPlanetRadiusM = d.RealPlanetRadiusM;
                    _profile.RealPlanetLodDetail = d.RealPlanetLodDetail;
                    _profile.RealPlanetCloudAltitudeM = d.RealPlanetCloudAltitudeM;
                    break;
            }

            ApplyEcologyChanges(true, ecoTile, ecoRegen);
            SetStatus($"已还原「{Level2Titles[g]}」为出厂默认。", MessageType.Info);
        }

        private void ConfirmAndResetAllToFactory()
        {
            if (!EditorUtility.DisplayDialog(
                    "全部还原出厂默认",
                    "确定要将草原生态、水体、平滑缓动、云层与太空星球全部参数还原为出厂默认值吗？\n\n（还原后可用 Ctrl+Z 撤销）",
                    "确定还原",
                    "取消"))
            {
                return;
            }

            if (_profile != null)
            {
                Undo.RecordObject(_profile, "全部还原生态出厂默认");
                TerrainTuningFactoryDefaults.ApplyFactoryTo(_profile);
                _profile.ClampAll();
                _profile.ApplyToRuntime(notifyLive: true, notifyTiles: true);
                EditorUtility.SetDirty(_profile);
                _dirtyEcoAsset = true;
                _pendingTerrainRegen = false;
                _profile.RequestRegenerateTerrain();
            }

            if (_waterProfile != null)
            {
                Undo.RecordObject(_waterProfile, "全部还原水体出厂默认");
                TerrainTuningFactoryDefaults.ApplyFactoryTo(_waterProfile);
                _waterProfile.EnableLiveOverride = false;
                TerrainWaterProfile.ClearLiveOverride();
                EditorUtility.SetDirty(_waterProfile);
                _dirtyWaterAsset = true;
                if (_waterMaterial != null)
                {
                    Undo.RecordObject(_waterMaterial, "还原水体材质出厂默认");
                    _waterProfile.ApplyToMaterial(_waterMaterial);
                    EditorUtility.SetDirty(_waterMaterial);
                    _dirtyWaterMatAsset = true;
                }
            }

            var sections = TerrainBiomeTuningRegistry.Sections;
            if (sections != null)
            {
                for (int i = 0; i < sections.Count; i++)
                {
                    sections[i]?.ResetSectionToFactory();
                }
            }

            _lastDirtyTime = EditorApplication.timeSinceStartup;
            FlushPendingAutoSave(silent: true);
            SetStatus($"已全部还原出厂默认并保存 {DateTime.Now:HH:mm:ss}", MessageType.Info);
            SceneView.RepaintAll();
        }

        // ────────────────────── 预设 / 导入导出 / 创建资产 ──────────────────────

        private void ApplyPresetAndRebuild(TerrainEcologyVisualPreset preset)
        {
            Undo.RecordObject(_profile, "切换生态预设");
            _profile.ApplyPreset(preset);
            _profile.ClampAll();
            EditorUtility.SetDirty(_profile);
            _dirtyEcoAsset = true;
            _lastDirtyTime = EditorApplication.timeSinceStartup;
            _pendingTerrainRegen = false;
            _profile.RequestRegenerateTerrain();
            SetStatus($"已切换预设「{TerrainEcologyProfile.GetPresetDisplayName(preset)}」。", MessageType.Info);
            SceneView.RepaintAll();
        }

        private void ApplyCompositionStyleAndRebuild(TerrainCompositionStyleVisualPreset style)
        {
            Undo.RecordObject(_profile, "切换构图风格预设");
            _profile.ApplyCompositionStyle(style);
            _profile.ClampAll();
            EditorUtility.SetDirty(_profile);
            _dirtyEcoAsset = true;
            _lastDirtyTime = EditorApplication.timeSinceStartup;
            _pendingTerrainRegen = false;
            _profile.RequestRegenerateTerrain();
            SetStatus($"已切换构图风格为「{TerrainEcologyProfile.GetCompositionStyleDisplayName(style)}」。", MessageType.Info);
            SceneView.RepaintAll();
        }

        private void ApplyWaterPreset(WaterStyleMode mode, string label)
        {
            if (_waterProfile == null) return;
            Undo.RecordObject(_waterProfile, "切换水面风格：" + label);
            _waterProfile.ApplyPreset(mode);
            MarkWaterChanged();
            SetStatus($"已切换水面风格为「{label}」。", MessageType.Info);
        }

        private void SetAllExpanded(bool expanded)
        {
            for (int i = 0; i < Level1Count; i++) _l1Expanded[i] = expanded;
            for (int i = 0; i < Level2Count; i++) _l2Expanded[i] = expanded;
        }

        private void CreateDefaultProfileAsset()
        {
            string dir = Path.GetDirectoryName(TerrainEcologyProfile.DefaultAssetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var asset = CreateInstance<TerrainEcologyProfile>();
            TerrainTuningFactoryDefaults.ApplyFactoryTo(asset);
            asset.ClampAll();
            AssetDatabase.CreateAsset(asset, TerrainEcologyProfile.DefaultAssetPath);
            AssetDatabase.SaveAssets();
            _profile = asset;
            _profile.ApplyToRuntime(notifyLive: true, notifyTiles: true);
            SetStatus($"已创建默认配置：{TerrainEcologyProfile.DefaultAssetPath}", MessageType.Info);
        }

        private void SaveAsNewPresetAsset()
        {
            string path = EditorUtility.SaveFilePanelInProject(
                "另存为新生态预设",
                "ecology_preset_custom",
                "asset",
                "选择保存新生态配置文件的位置（支持跨场景复用）",
                "Assets/GameRes/Raw/Terrain/Planets/earth");
            if (string.IsNullOrEmpty(path)) return;
            var clone = Instantiate(_profile);
            clone.PresetLabel = Path.GetFileNameWithoutExtension(path);
            AssetDatabase.CreateAsset(clone, path);
            AssetDatabase.SaveAssets();
            _profile = clone;
            SetStatus($"已另存为新预设：{path}", MessageType.Info);
        }

        private void ExportPresetJson()
        {
            const string defaultDir = "G:/AI-Work/Output/terrain-pcg-showcase/presets";
            Directory.CreateDirectory(defaultDir);
            string path = EditorUtility.SaveFilePanel("导出参数 JSON", defaultDir, "ecology_preset", "json");
            if (string.IsNullOrEmpty(path)) return;
            File.WriteAllText(path, _profile.ExportJson(prettyPrint: true));
            SetStatus($"已导出参数 JSON：{path}", MessageType.Info);
        }

        private void ImportPresetJson()
        {
            const string defaultDir = "G:/AI-Work/Output/terrain-pcg-showcase/presets";
            string startDir = Directory.Exists(defaultDir) ? defaultDir : "G:/AI-Work/Output";
            string path = EditorUtility.OpenFilePanel("导入参数 JSON", startDir, "json");
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            Undo.RecordObject(_profile, "导入参数 JSON");
            if (_profile.ImportJson(File.ReadAllText(path)))
            {
                EditorUtility.SetDirty(_profile);
                _dirtyEcoAsset = true;
                _lastDirtyTime = EditorApplication.timeSinceStartup;
                _pendingTerrainRegen = false;
                _profile.RequestRegenerateTerrain();
                SetStatus($"已导入并应用 JSON 预设：{Path.GetFileName(path)}", MessageType.Info);
            }
            else
            {
                SetStatus($"导入 JSON 失败，请检查文件格式：{path}", MessageType.Error);
            }
        }

        private void SetStatus(string msg, MessageType type)
        {
            _statusMessage = msg;
            _statusType = type;
        }

        private static bool M(float a, float b) => TerrainTuningFactoryDefaults.IsModified(a, b);
        private static bool M(int a, int b) => TerrainTuningFactoryDefaults.IsModified(a, b);
        private static bool M(bool a, bool b) => TerrainTuningFactoryDefaults.IsModified(a, b);
        private static bool M(Color a, Color b) => TerrainTuningFactoryDefaults.IsModified(a, b);
    }
}
