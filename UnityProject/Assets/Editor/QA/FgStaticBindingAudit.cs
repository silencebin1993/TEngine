using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using GameConfig;
using GameConfig.fg;
using GameLogic.Localization;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// FG15-ACC-03：Unity 绑定与资源静态审计工具（batchmode 可重复运行，不进 Play 模式，不修改当前打开的场景）。
    ///
    /// 审计范围：
    ///   A. Prefab / Scene 缺失脚本（Missing Script）、断链序列化 GUID 引用、关键组件空序列化引用（MeshFilter / Renderer / UIDocument）；
    ///   B. 材质（.mat）断链 GUID；
    ///   C. UXML / USS 引用断链（&lt;Style&gt;、&lt;Template&gt;、url()、@import）与 UXML @key 本地化键存在性；
    ///   D. Luban 配置表（底盘 / 组件 / 固件 / 敌人 / 通知 / 世界事件）引用的图标与音频资源存在性、
    ///      feature-art-catalog.json 非空槽位绑定存在性、AssetBundleCollectorSetting.asset 收集路径存在性；
    ///   E. 负向自测（在临时目录构造缺脚本 Prefab、空关键字段 Prefab、断链 GUID Prefab/Scene、断链 UXML/USS、
    ///      非法配置资源名，断言工具必报出；合法对照资产 0 误报；finally 彻底清理临时目录）。
    ///
    /// 命令行入口（经 tools/unity-validate.sh 影子工程或 batchmode）：
    ///   - 全量审计（含负向自测）：GameLogic.EditorTools.FgStaticBindingAudit.RunAll
    ///   - 菜单等价入口：GameLogic.EditorTools.FgStaticBindingAudit.RunFromMenu
    ///   - 仅负向自测：GameLogic.EditorTools.FgStaticBindingAudit.RunNegativeSelfTest
    ///   - 并入全量自检：CellFrameworkValidate 中注册 Seg("FgStaticBindingAudit", FgStaticBindingAudit.Run)
    /// </summary>
    public static class FgStaticBindingAudit
    {
        private const string TempFolder = "Assets/_FgStaticAuditTmp";
        private const string IconsRoot = "Assets/GameRes/Raw/UI/Icons";
        private const string AudiosRoot = "Assets/GameRes/Raw/Audios";
        private const string GameResRawRoot = "Assets/GameRes/Raw";
        private const string ArtCatalogPath = "Assets/GameRes/Raw/Configs/ArtBinding/feature-art-catalog.json";
        private const string CollectorSettingPath = "Assets/Editor/AssetBundleCollector/AssetBundleCollectorSetting.asset";

        /// <summary>不纳入扫描的第三方/示例/本地预览临时目录。</summary>
        private static readonly string[] ExcludedPrefixes =
        {
            "Assets/TextMesh Pro/Examples & Extras/",
            "Assets/PresentationLab/ArtPreview/_StepPreview/",
            "Assets/Plugins/Sirenix/",
        };

        /// <summary>Unity 内置虚拟 GUID（unity_builtin_extra / default resources），不计为缺失资产。</summary>
        private static readonly HashSet<string> BuiltinGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "0000000000000000e000000000000000",
            "0000000000000000f000000000000000",
            "0000000000000000d000000000000000",
        };

        /// <summary>
        /// 显式具名已登记基线（仅覆盖 2026-12-17 代码缺口审计已上报登记的存量历史问题，绝不掩盖任何新增缺陷）。
        /// 一旦对应条目修复，基线匹配数自然降为 0 并可从本表移除。
        /// </summary>
        private static readonly Dictionary<string, string> KnownRegisteredPrefabBrokenGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Assets/GameRes/Raw/Actor/Player/player_chassis/player_chassis.prefab|0c53fd3b36655bc46a098665c6635d1e"] =
                "GAP-NEW-P1-01：旧细胞/混元产物 player_chassis.prefab 的 m_Mesh 断链 GUID，已上报待清理/重绑",
        };

        private static readonly Dictionary<string, string> KnownRegisteredArtCatalogGaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["custom.mch_player_tracked_base|mch_player_tracked_base"] =
                "GAP-NEW-P1-03：feature-art-catalog.json 中履带底盘模型尚未入库但填了非空 location，已上报待置空或补资产",
        };

        private static readonly Dictionary<string, string> KnownRegisteredCollectorPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Assets/GameRes/Raw/Fonts"] = "GAP-NEW-P1-02：AssetBundleCollectorSetting.asset 空占位收集目录（已上报 FG15-ACC-05 前清理）",
            ["Assets/GameRes/Raw/Materials"] = "GAP-NEW-P1-02：AssetBundleCollectorSetting.asset 空占位收集目录（已上报 FG15-ACC-05 前清理）",
            ["Assets/GameRes/Raw/UIRaw/Raw"] = "GAP-NEW-P1-02：AssetBundleCollectorSetting.asset 空占位收集目录（已上报 FG15-ACC-05 前清理）",
        };

        private static readonly Regex ScriptLineRegex = new Regex(
            @"^\s*m_Script:\s*\{fileID:\s*(-?\d+)(?:,\s*guid:\s*([0-9a-fA-F]{32}))?",
            RegexOptions.Compiled);

        private static readonly Regex GuidRefRegex = new Regex(
            @"\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-fA-F]{32}),\s*type:\s*(\d+)\}",
            RegexOptions.Compiled);

        private static readonly Regex UxmlSrcRegex = new Regex(
            @"<(?:[A-Za-z_][\w\-]*:)?(Style|Template)\b[^>]*\bsrc\s*=\s*""([^""]*)""",
            RegexOptions.Compiled);

        private static readonly Regex UxmlAtKeyRegex = new Regex(
            @"\b(?:text|label|tooltip)\s*=\s*""@([A-Za-z0-9_.\-]+)""",
            RegexOptions.Compiled);

        private static readonly Regex UssCommentRegex = new Regex(
            @"/\*.*?\*/",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex UssUrlRegex = new Regex(
            @"url\(\s*['""]?([^'""\)]+)['""]?\s*\)",
            RegexOptions.Compiled);

        private static readonly Regex UssImportRegex = new Regex(
            @"@import\s+['""]([^'""]+)['""]",
            RegexOptions.Compiled);

        private static readonly Regex CollectorPathRegex = new Regex(
            @"^\s*(?:-\s*)?CollectPath:\s*([^\r\n#]+)",
            RegexOptions.Compiled);

        private static StringBuilder _report;
        private static int _fail;

        /// <summary>单条静态审计缺陷记录。</summary>
        public readonly struct AuditFinding
        {
            public readonly string Category;
            public readonly string AssetPath;
            public readonly string Detail;
            public readonly bool IsKnownBaseline;
            public readonly string BaselineNote;

            public AuditFinding(string category, string assetPath, string detail, bool isKnownBaseline = false, string baselineNote = null)
            {
                Category = category;
                AssetPath = assetPath;
                Detail = detail;
                IsKnownBaseline = isKnownBaseline;
                BaselineNote = baselineNote;
            }

            public override string ToString() => $"{AssetPath}（{Category}：{Detail}）";
        }

        /// <summary>占位美术绑定清点摘要（供 FG15-ACC-03 对账）。</summary>
        public struct PlaceholderSummary
        {
            public int TotalSlots;
            public int BoundSlots;
            public int PendingSlots;
            public int RetiredSlots;
        }

        [Serializable]
        private sealed class ArtCatalogRoot
        {
            public int version = 0;
            public ArtCatalogSlot[] slots = null;
        }

        [Serializable]
        private sealed class ArtCatalogSlot
        {
            public string id = null;
            public string location = null;
            public string folderHint = null;
            public bool retired = false;
        }

        /// <summary>batchmode 全量静态审计入口（含负向自测）。可通过环境变量 BINGAMES_STATIC_AUDIT_OUT 导出报告文件。</summary>
        public static void RunAll()
        {
            var report = new StringBuilder();
            int fail = Run(report);
            report.AppendLine(fail == 0 ? "全部通过" : $"失败 {fail} 项");
            WriteOptionalReport(report);
            Debug.Log(report.ToString());
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(fail == 0 ? 0 : 1);
            }
        }

        /// <summary>QA 菜单入口：运行 FG15-ACC-03 全量静态绑定与资源审计（含负向自测）。</summary>
        [MenuItem("QA/自检/FG15-ACC-03 静态绑定与资源审计")]
        public static void RunFromMenu()
        {
            RunAll();
        }

        /// <summary>QA 菜单及 batchmode 独立负向自测入口：仅验证工具对缺脚本、空引用、断链必报出且合法对照 0 误报。</summary>
        [MenuItem("QA/自检/FG15-ACC-03 静态绑定负向自测")]
        public static void RunNegativeSelfTest()
        {
            var report = new StringBuilder();
            int fail = RunNegativeOnly(report);
            report.AppendLine(fail == 0 ? "全部通过" : $"失败 {fail} 项");
            WriteOptionalReport(report);
            Debug.Log(report.ToString());
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(fail == 0 ? 0 : 1);
            }
        }

        /// <summary>并入 CellFrameworkValidate.RunAll 的标准段入口。</summary>
        public static int Run(StringBuilder report)
        {
            _report = report;
            _fail = 0;
            Line("\n[静态绑定] Unity 绑定与资源静态审计（FG15-ACC-03）");
            try
            {
                ConfigSystem.Instance.Load();
                GameText.Reload();

                AuditPrefabsAndScenes();
                AuditMaterials();
                AuditUiAssets();
                AuditConfigsAndCatalog();
                CheckNegativeSuite();
            }
            catch (Exception e)
            {
                Fail($"静态绑定审计抛异常：{e}");
            }
            finally
            {
                DeleteTemp();
            }
            return _fail;
        }

        /// <summary>仅跑负向自测段（供独立验证或单测调用）。</summary>
        public static int RunNegativeOnly(StringBuilder report)
        {
            _report = report;
            _fail = 0;
            Line("\n[静态绑定·负向自测] FG15-ACC-03 负向矩阵");
            try
            {
                ConfigSystem.Instance.Load();
                GameText.Reload();
                CheckNegativeSuite();
            }
            catch (Exception e)
            {
                Fail($"静态绑定负向自测抛异常：{e}");
            }
            finally
            {
                DeleteTemp();
            }
            return _fail;
        }

        // ── A. Prefab / Scene 扫描 ────────────────────────────────────────────

        private static void AuditPrefabsAndScenes()
        {
            List<AuditFinding> prefabFindings = ScanPrefabs("Assets", applyKnownBaseline: true, out int prefabCount);
            List<AuditFinding> sceneFindings = ScanScenes("Assets", applyKnownBaseline: true, out int sceneCount);

            List<AuditFinding> prefabMissingScripts = prefabFindings.Where(f => f.Category == "MissingScript" && !f.IsKnownBaseline).ToList();
            List<AuditFinding> sceneMissingScripts = sceneFindings.Where(f => f.Category == "MissingScript" && !f.IsKnownBaseline).ToList();
            List<AuditFinding> prefabRefErrors = prefabFindings.Where(f => f.Category != "MissingScript" && !f.IsKnownBaseline).ToList();
            List<AuditFinding> sceneRefErrors = sceneFindings.Where(f => f.Category != "MissingScript" && !f.IsKnownBaseline).ToList();
            List<AuditFinding> baselineHits = prefabFindings.Concat(sceneFindings).Where(f => f.IsKnownBaseline).ToList();

            Expect(prefabCount > 0 && prefabMissingScripts.Count == 0,
                $"Prefab 缺失脚本 = 0（扫描 {prefabCount} 份，未登记缺脚本 {prefabMissingScripts.Count}{FormatSamples(prefabMissingScripts)}）");
            Expect(sceneCount > 0 && sceneMissingScripts.Count == 0,
                $"Scene 缺失脚本 = 0（扫描 {sceneCount} 份，未登记缺脚本 {sceneMissingScripts.Count}{FormatSamples(sceneMissingScripts)}）");
            Expect(prefabRefErrors.Count == 0,
                $"Prefab 断链 GUID / 关键空序列化引用 = 0（未登记 {prefabRefErrors.Count}{FormatSamples(prefabRefErrors)}；已登记基线 {baselineHits.Count} 处）");
            Expect(sceneRefErrors.Count == 0,
                $"Scene 断链 GUID / 关键空序列化引用 = 0（未登记 {sceneRefErrors.Count}{FormatSamples(sceneRefErrors)}）");

            foreach (AuditFinding b in baselineHits)
            {
                Line($"  · [已登记基线] {b.AssetPath}：{b.Detail}（{b.BaselineNote}）");
            }
        }

        /// <summary>扫描指定目录下全部 Prefab（组件层 + YAML 断链 GUID 层）。</summary>
        public static List<AuditFinding> ScanPrefabs(string rootFolder, bool applyKnownBaseline, out int scannedCount)
        {
            var findings = new List<AuditFinding>();
            List<string> paths = EnumerateAssetFiles(rootFolder, ".prefab");
            scannedCount = paths.Count;

            foreach (string assetPath in paths)
            {
                string fullPath = ToFullPath(assetPath);
                var recordedKeys = new HashSet<string>(StringComparer.Ordinal);

                // 1) YAML 层扫描：检出 m_Script 缺失与断链外部 GUID（比反序列化后还能拿到精确 GUID）
                ScanYamlFile(assetPath, fullPath, applyKnownBaseline, findings, recordedKeys);

                // 2) Unity 运行时对象层扫描：检出缺失脚本、坏 ObjectReference、关键组件空序列化字段
                GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                if (root == null)
                {
                    findings.Add(new AuditFinding("LoadFailed", assetPath, "AssetDatabase 无法加载 Prefab"));
                    continue;
                }

                Transform[] allTransforms = root.GetComponentsInChildren<Transform>(true);
                foreach (Transform tr in allTransforms)
                {
                    GameObject go = tr.gameObject;
                    string nodePath = GetHierarchyPath(root.transform, tr);

                    int missingCount = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go);
                    if (missingCount > 0)
                    {
                        string key = $"{assetPath}|MissingScript|{nodePath}";
                        if (recordedKeys.Add(key) && !findings.Any(f => f.AssetPath == assetPath && f.Category == "MissingScript"))
                        {
                            findings.Add(new AuditFinding("MissingScript", assetPath, $"节点 {nodePath} 存在 {missingCount} 个缺失脚本"));
                        }
                    }

                    Component[] components = go.GetComponents<Component>();
                    foreach (Component comp in components)
                    {
                        if (comp == null)
                        {
                            if (!findings.Any(f => f.AssetPath == assetPath && f.Category == "MissingScript"))
                            {
                                findings.Add(new AuditFinding("MissingScript", assetPath, $"节点 {nodePath} 存在空 Component 槽（缺失脚本）"));
                            }
                            continue;
                        }

                        // 通用断链序列化引用（有非零 InstanceID 但解析不到对象）
                        var so = new SerializedObject(comp);
                        SerializedProperty prop = so.GetIterator();
                        bool enterChildren = true;
                        while (prop.NextVisible(enterChildren))
                        {
                            enterChildren = true;
                            if (prop.propertyType == SerializedPropertyType.ObjectReference
                                && prop.objectReferenceValue == null
                                && prop.objectReferenceInstanceIDValue != 0)
                            {
                                bool coveredByYaml = findings.Any(f => f.AssetPath == assetPath && f.Category == "BrokenGuid");
                                if (!coveredByYaml)
                                {
                                    findings.Add(new AuditFinding("BrokenSerializedRef", assetPath,
                                        $"节点 {nodePath}.{comp.GetType().Name}.{prop.propertyPath} 存在悬空引用"));
                                }
                            }
                        }

                        // 关键渲染 / UI 组件空序列化引用
                        if (comp is MeshFilter mf && mf.sharedMesh == null)
                        {
                            bool coveredByYaml = findings.Any(f => f.AssetPath == assetPath && f.Category == "BrokenGuid");
                            if (!coveredByYaml)
                            {
                                findings.Add(new AuditFinding("NullCriticalRef", assetPath,
                                    $"节点 {nodePath}.MeshFilter.sharedMesh 为空"));
                            }
                        }
                        else if (comp is MeshRenderer || comp is SkinnedMeshRenderer)
                        {
                            var renderer = (Renderer)comp;
                            Material[] mats = renderer.sharedMaterials;
                            if (mats == null || mats.Length == 0)
                            {
                                findings.Add(new AuditFinding("NullCriticalRef", assetPath,
                                    $"节点 {nodePath}.{comp.GetType().Name}.sharedMaterials 为空数组"));
                            }
                            else
                            {
                                for (int i = 0; i < mats.Length; i++)
                                {
                                    if (mats[i] == null)
                                    {
                                        findings.Add(new AuditFinding("NullCriticalRef", assetPath,
                                            $"节点 {nodePath}.{comp.GetType().Name}.sharedMaterials[{i}] 为空"));
                                    }
                                }
                            }
                        }
                        else if (comp is UIDocument uiDoc)
                        {
                            if (uiDoc.visualTreeAsset == null)
                            {
                                findings.Add(new AuditFinding("NullCriticalRef", assetPath,
                                    $"节点 {nodePath}.UIDocument.visualTreeAsset 为空"));
                            }
                            if (uiDoc.panelSettings == null)
                            {
                                findings.Add(new AuditFinding("NullCriticalRef", assetPath,
                                    $"节点 {nodePath}.UIDocument.panelSettings 为空"));
                            }
                        }
                    }
                }
            }

            return findings;
        }

        /// <summary>扫描指定目录下全部 .unity 场景（纯 YAML 只读扫描，不切换/污染当前打开场景）。</summary>
        public static List<AuditFinding> ScanScenes(string rootFolder, bool applyKnownBaseline, out int scannedCount)
        {
            var findings = new List<AuditFinding>();
            List<string> paths = EnumerateAssetFiles(rootFolder, ".unity");
            scannedCount = paths.Count;

            foreach (string assetPath in paths)
            {
                ScanYamlFile(assetPath, ToFullPath(assetPath), applyKnownBaseline, findings, new HashSet<string>(StringComparer.Ordinal));
            }
            return findings;
        }

        // ── B. 材质 .mat 断链 GUID 扫描 ───────────────────────────────────────

        private static void AuditMaterials()
        {
            List<string> mats = EnumerateAssetFiles("Assets", ".mat");
            var findings = new List<AuditFinding>();
            foreach (string matPath in mats)
            {
                ScanYamlGuidsOnly(matPath, ToFullPath(matPath), findings);
            }
            Expect(mats.Count > 0 && findings.Count == 0,
                $"材质 .mat 断链 GUID = 0（扫描 {mats.Count} 份，发现 {findings.Count}{FormatSamples(findings)}）");
        }

        // ── C. UXML / USS 断链与 @key 扫描 ────────────────────────────────────

        private static void AuditUiAssets()
        {
            List<AuditFinding> findings = ScanUiAssets("Assets", checkLocKeys: true, out int uxmlCount, out int ussCount);
            List<AuditFinding> linkErrors = findings.Where(f => f.Category != "MissingLocKey").ToList();
            List<AuditFinding> keyErrors = findings.Where(f => f.Category == "MissingLocKey").ToList();

            Expect(uxmlCount > 0 && ussCount > 0 && linkErrors.Count == 0,
                $"UXML/USS 引用断链 = 0（扫描 UXML {uxmlCount} 份、USS {ussCount} 份，断链 {linkErrors.Count}{FormatSamples(linkErrors)}）");
            Expect(keyErrors.Count == 0,
                $"UXML @key 文本键缺失 = 0（缺失 {keyErrors.Count}{FormatSamples(keyErrors)}）");
        }

        /// <summary>扫描指定目录下全部 UXML 与 USS 的文件引用及 @key 本地化键。</summary>
        public static List<AuditFinding> ScanUiAssets(string rootFolder, bool checkLocKeys, out int uxmlCount, out int ussCount)
        {
            var findings = new List<AuditFinding>();
            List<string> uxmls = EnumerateAssetFiles(rootFolder, ".uxml");
            List<string> usss = EnumerateAssetFiles(rootFolder, ".uss");
            uxmlCount = uxmls.Count;
            ussCount = usss.Count;

            foreach (string assetPath in uxmls)
            {
                string fullPath = ToFullPath(assetPath);
                string text = File.ReadAllText(fullPath, Encoding.UTF8);

                foreach (Match m in UxmlSrcRegex.Matches(text))
                {
                    string tag = m.Groups[1].Value;
                    string src = m.Groups[2].Value;
                    if (!TryResolveUiRef(src, fullPath, out bool isBuiltin, out string targetFull))
                    {
                        findings.Add(new AuditFinding("UxmlBrokenRef", assetPath, $"<{tag} src=\"{src}\"> 路径无效"));
                        continue;
                    }
                    if (!isBuiltin && !File.Exists(targetFull))
                    {
                        findings.Add(new AuditFinding("UxmlBrokenRef", assetPath, $"<{tag} src=\"{src}\"> 目标不存在"));
                    }
                }

                if (checkLocKeys)
                {
                    foreach (Match m in UxmlAtKeyRegex.Matches(text))
                    {
                        string key = m.Groups[1].Value;
                        if (!GameText.Has(key))
                        {
                            findings.Add(new AuditFinding("MissingLocKey", assetPath, $"UXML 文本键 @{key} 在 fg.TbLocText 中不存在"));
                        }
                    }
                }
            }

            foreach (string assetPath in usss)
            {
                string fullPath = ToFullPath(assetPath);
                string text = UssCommentRegex.Replace(File.ReadAllText(fullPath, Encoding.UTF8), string.Empty);

                foreach (Match m in UssUrlRegex.Matches(text))
                {
                    string src = m.Groups[1].Value.Trim();
                    if (!TryResolveUiRef(src, fullPath, out bool isBuiltin, out string targetFull))
                    {
                        findings.Add(new AuditFinding("UssBrokenRef", assetPath, $"url(\"{src}\") 路径无效"));
                        continue;
                    }
                    if (!isBuiltin && !File.Exists(targetFull))
                    {
                        findings.Add(new AuditFinding("UssBrokenRef", assetPath, $"url(\"{src}\") 目标不存在"));
                    }
                }

                foreach (Match m in UssImportRegex.Matches(text))
                {
                    string src = m.Groups[1].Value.Trim();
                    if (!TryResolveUiRef(src, fullPath, out bool isBuiltin, out string targetFull))
                    {
                        findings.Add(new AuditFinding("UssBrokenRef", assetPath, $"@import \"{src}\" 路径无效"));
                        continue;
                    }
                    if (!isBuiltin && !File.Exists(targetFull))
                    {
                        findings.Add(new AuditFinding("UssBrokenRef", assetPath, $"@import \"{src}\" 目标不存在"));
                    }
                }
            }

            return findings;
        }

        // ── D. Luban 配置表与资源绑定存在性 ───────────────────────────────────

        private static void AuditConfigsAndCatalog()
        {
            Tables tables = ConfigSystem.Instance.Tables;
            Expect(tables != null && GameText.LoadError == null,
                $"Luban 配置与 fg.TbLocText 加载正常（文本键 {GameText.Count} 条，错误：{GameText.LoadError ?? "无"}）");
            if (tables == null)
            {
                return;
            }

            HashSet<string> iconPool = CollectBasenames(IconsRoot, ".png");
            HashSet<string> audioPool = CollectBasenames(AudiosRoot, null);
            HashSet<string> gameResPool = CollectBasenames(GameResRawRoot, null);

            var configFindings = new List<AuditFinding>();

            foreach (Chassis row in tables.TbChassis.DataList)
            {
                ValidateConfigAssetRef("fg.TbChassis", row.Id, "iconId", row.IconId, iconPool, configFindings);
                ValidateConfigAssetRef("fg.TbChassis", row.Id, "sfxMove", row.SfxMove, audioPool, configFindings);
            }
            foreach (CombatComponent row in tables.TbCombatComponent.DataList)
            {
                ValidateConfigAssetRef("fg.TbCombatComponent", row.Id, "icon", row.Icon, iconPool, configFindings);
            }
            foreach (FirmwareKind row in tables.TbFirmwareKind.DataList)
            {
                ValidateConfigAssetRef("fg.TbFirmwareKind", row.Id, "icon", row.Icon, iconPool, configFindings);
            }
            foreach (MechEnemy row in tables.TbMechEnemy.DataList)
            {
                ValidateConfigAssetRef("fg.TbMechEnemy", row.Id, "iconId", row.IconId, iconPool, configFindings);
                ValidateConfigAssetRef("fg.TbMechEnemy", row.Id, "sfxId", row.SfxId, audioPool, configFindings);
            }
            foreach (NotifyTier row in tables.TbNotifyTier.DataList)
            {
                ValidateConfigAssetRef("fg.TbNotifyTier", row.Id, "sfxId", row.SfxId, audioPool, configFindings);
            }
            foreach (WorldEvent row in tables.TbWorldEvent.DataList)
            {
                ValidateConfigAssetRef("fg.TbWorldEvent", row.Id, "sfxWarn", row.SfxWarn, audioPool, configFindings);
            }

            Expect(configFindings.Count == 0,
                $"Luban 配置表引用的图标 / 音频资源全部存在（图标池 {iconPool.Count}、音频池 {audioPool.Count}，缺失 {configFindings.Count}{FormatSamples(configFindings)}）");

            // feature-art-catalog.json 槽位绑定存在性
            List<AuditFinding> catalogFindings = ScanArtCatalog(gameResPool, applyKnownBaseline: true, out PlaceholderSummary summary);
            List<AuditFinding> catalogErrors = catalogFindings.Where(f => !f.IsKnownBaseline).ToList();
            List<AuditFinding> catalogBaseline = catalogFindings.Where(f => f.IsKnownBaseline).ToList();

            Expect(summary.TotalSlots > 0 && catalogErrors.Count == 0,
                $"feature-art-catalog.json 非空槽位绑定存在（总槽位 {summary.TotalSlots}，已绑 {summary.BoundSlots}，待制作 {summary.PendingSlots}，退役 {summary.RetiredSlots}；未登记断链 {catalogErrors.Count}{FormatSamples(catalogErrors)}；已登记基线 {catalogBaseline.Count}）");
            foreach (AuditFinding b in catalogBaseline)
            {
                Line($"  · [已登记基线] {b.AssetPath}：{b.Detail}（{b.BaselineNote}）");
            }

            // AssetBundleCollectorSetting.asset 收集路径存在性
            List<AuditFinding> collectorFindings = ScanAssetBundleCollector(applyKnownBaseline: true, out int collectorCount);
            List<AuditFinding> collectorErrors = collectorFindings.Where(f => !f.IsKnownBaseline).ToList();
            List<AuditFinding> collectorBaseline = collectorFindings.Where(f => f.IsKnownBaseline).ToList();

            Expect(collectorCount > 0 && collectorErrors.Count == 0,
                $"AssetBundleCollectorSetting.asset 收集路径存在（共 {collectorCount} 条，未登记缺失 {collectorErrors.Count}{FormatSamples(collectorErrors)}；已登记基线 {collectorBaseline.Count}）");
            foreach (AuditFinding b in collectorBaseline)
            {
                Line($"  · [已登记基线] {b.AssetPath}：{b.Detail}（{b.BaselineNote}）");
            }
        }

        /// <summary>校验单条配置表资源名是否存在于目标资源池（空字符串与 "none" 视作可选空槽跳过）。</summary>
        public static bool ValidateConfigAssetRef(string tableName, string rowId, string fieldName, string assetRef, HashSet<string> pool, List<AuditFinding> findings)
        {
            if (string.IsNullOrWhiteSpace(assetRef) || string.Equals(assetRef, "none", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string key = Path.GetFileNameWithoutExtension(assetRef.Trim());
            if (pool.Contains(key) || pool.Contains(assetRef.Trim()))
            {
                return true;
            }
            findings?.Add(new AuditFinding("MissingConfigAsset", $"{tableName}[{rowId}].{fieldName}", $"引用资源 \"{assetRef}\" 不存在"));
            return false;
        }

        /// <summary>扫描 feature-art-catalog.json 中的非空非退役槽位绑定。</summary>
        public static List<AuditFinding> ScanArtCatalog(HashSet<string> gameResPool, bool applyKnownBaseline, out PlaceholderSummary summary)
        {
            summary = default;
            var findings = new List<AuditFinding>();
            string fullPath = ToFullPath(ArtCatalogPath);
            if (!File.Exists(fullPath))
            {
                findings.Add(new AuditFinding("MissingFile", ArtCatalogPath, "美术槽位目录文件不存在"));
                return findings;
            }

            ArtCatalogRoot root = JsonUtility.FromJson<ArtCatalogRoot>(File.ReadAllText(fullPath, Encoding.UTF8));
            if (root?.slots == null)
            {
                findings.Add(new AuditFinding("ParseFailed", ArtCatalogPath, "无法解析 slots 数组"));
                return findings;
            }

            summary.TotalSlots = root.slots.Length;
            foreach (ArtCatalogSlot slot in root.slots)
            {
                if (slot == null)
                {
                    continue;
                }
                if (slot.retired)
                {
                    summary.RetiredSlots++;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(slot.location))
                {
                    summary.PendingSlots++;
                    continue;
                }

                summary.BoundSlots++;
                string loc = slot.location.Trim();
                bool exists = loc.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                    ? File.Exists(ToFullPath(loc))
                    : (gameResPool.Contains(loc) || gameResPool.Contains(Path.GetFileNameWithoutExtension(loc)));

                if (!exists)
                {
                    string baselineKey = $"{slot.id}|{loc}";
                    if (applyKnownBaseline && KnownRegisteredArtCatalogGaps.TryGetValue(baselineKey, out string note))
                    {
                        findings.Add(new AuditFinding("BrokenArtSlot", ArtCatalogPath, $"槽位 {slot.id} -> \"{loc}\" 不存在", true, note));
                    }
                    else
                    {
                        findings.Add(new AuditFinding("BrokenArtSlot", ArtCatalogPath, $"槽位 {slot.id} -> \"{loc}\" 不存在"));
                    }
                }
            }
            return findings;
        }

        /// <summary>扫描 YooAsset AssetBundleCollectorSetting.asset 中的 CollectPath 存在性。</summary>
        public static List<AuditFinding> ScanAssetBundleCollector(bool applyKnownBaseline, out int collectorCount)
        {
            collectorCount = 0;
            var findings = new List<AuditFinding>();
            string fullPath = ToFullPath(CollectorSettingPath);
            if (!File.Exists(fullPath))
            {
                findings.Add(new AuditFinding("MissingFile", CollectorSettingPath, "YooAsset 收集配置文件不存在"));
                return findings;
            }

            foreach (string line in File.ReadLines(fullPath, Encoding.UTF8))
            {
                Match m = CollectorPathRegex.Match(line);
                if (!m.Success)
                {
                    continue;
                }
                collectorCount++;
                string collectPath = m.Groups[1].Value.Trim().Trim('"', '\'');
                string target = ToFullPath(collectPath);
                if (!Directory.Exists(target) && !File.Exists(target))
                {
                    if (applyKnownBaseline && KnownRegisteredCollectorPaths.TryGetValue(collectPath, out string note))
                    {
                        findings.Add(new AuditFinding("MissingCollectorPath", CollectorSettingPath, $"CollectPath \"{collectPath}\" 不存在", true, note));
                    }
                    else
                    {
                        findings.Add(new AuditFinding("MissingCollectorPath", CollectorSettingPath, $"CollectPath \"{collectPath}\" 不存在"));
                    }
                }
            }
            return findings;
        }

        // ── E. 负向自测（必报缺脚本、空引用、断链；合法对照 0 误报） ──────────

        private static void CheckNegativeSuite()
        {
            Line("  [负向自测] 构造临时缺陷样本验证必报与合法对照 0 误报");
            DeleteTemp();
            AssetDatabase.CreateFolder("Assets", TempFolder.Substring("Assets/".Length));

            // 1) 负向：Prefab 缺失脚本（伪造无效 m_Script GUID）
            string missingScriptPrefab = TempFolder + "/NegMissingScript.prefab";
            File.WriteAllText(ToFullPath(missingScriptPrefab),
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!1 &1001\nGameObject:\n  m_Name: NegMissingScript\n  m_Component:\n  - component: {fileID: 1002}\n  - component: {fileID: 1003}\n" +
                "--- !u!4 &1002\nTransform:\n  m_GameObject: {fileID: 1001}\n" +
                "--- !u!114 &1003\nMonoBehaviour:\n  m_GameObject: {fileID: 1001}\n  m_Script: {fileID: 11500000, guid: deadbeefdeadbeefdeadbeefdeadbeef, type: 3}\n",
                Encoding.UTF8);
            AssetDatabase.ImportAsset(missingScriptPrefab, ImportAssetOptions.ForceSynchronousImport);

            // 2) 负向：Prefab 关键序列化字段为空（MeshFilter.sharedMesh == null 且 MeshRenderer.sharedMaterials[0] == null）
            string nullRefsPrefab = TempFolder + "/NegNullRefs.prefab";
            var goNull = new GameObject("NegNullRefs");
            try
            {
                goNull.AddComponent<MeshFilter>();
                MeshRenderer mr = goNull.AddComponent<MeshRenderer>();
                mr.sharedMaterials = new Material[] { null };
                PrefabUtility.SaveAsPrefabAsset(goNull, nullRefsPrefab);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(goNull);
            }

            // 3) 负向：Prefab YAML 断链 GUID（m_Mesh 指向不存在的 GUID）
            string brokenGuidPrefab = TempFolder + "/NegBrokenGuid.prefab";
            File.WriteAllText(ToFullPath(brokenGuidPrefab),
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!1 &2001\nGameObject:\n  m_Name: NegBrokenGuid\n  m_Component:\n  - component: {fileID: 2002}\n  - component: {fileID: 2003}\n" +
                "--- !u!4 &2002\nTransform:\n  m_GameObject: {fileID: 2001}\n" +
                "--- !u!33 &2003\nMeshFilter:\n  m_GameObject: {fileID: 2001}\n  m_Mesh: {fileID: 4300000, guid: cafebabecafebabecafebabecafebabe, type: 3}\n",
                Encoding.UTF8);
            AssetDatabase.ImportAsset(brokenGuidPrefab, ImportAssetOptions.ForceSynchronousImport);

            // 4) 负向：Scene YAML 缺失脚本 + 断链 GUID
            string brokenScene = TempFolder + "/NegBrokenScene.unity";
            File.WriteAllText(ToFullPath(brokenScene),
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!1 &3001\nGameObject:\n  m_Name: NegSceneObj\n  m_Component:\n  - component: {fileID: 3002}\n  - component: {fileID: 3003}\n  - component: {fileID: 3004}\n" +
                "--- !u!4 &3002\nTransform:\n  m_GameObject: {fileID: 3001}\n" +
                "--- !u!114 &3003\nMonoBehaviour:\n  m_GameObject: {fileID: 3001}\n  m_Script: {fileID: 11500000, guid: 11112222333344445555666677778888, type: 3}\n" +
                "--- !u!33 &3004\nMeshFilter:\n  m_GameObject: {fileID: 3001}\n  m_Mesh: {fileID: 4300000, guid: 99998888777766665555444433332222, type: 3}\n",
                Encoding.UTF8);

            // 5) 负向：UXML / USS 断链 + 缺失 @key
            string brokenUxml = TempFolder + "/NegBroken.uxml";
            File.WriteAllText(ToFullPath(brokenUxml),
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "  <Style src=\"nonexistent_style_fg15.uss\" />\n" +
                "  <ui:Template name=\"BadTpl\" src=\"nonexistent_tpl_fg15.uxml\" />\n" +
                "  <ui:Label text=\"@nonexistent.key.fg15_audit_neg\" />\n" +
                "</ui:UXML>\n",
                Encoding.UTF8);
            string brokenUss = TempFolder + "/NegBroken.uss";
            File.WriteAllText(ToFullPath(brokenUss),
                "@import \"nonexistent_inc_fg15.uss\";\n" +
                ".bad { background-image: url(\"nonexistent_tex_fg15.png\"); }\n",
                Encoding.UTF8);

            // 6) 正对照：合法 Prefab + 合法 UXML/USS
            string okSub = TempFolder + "/ValidControl";
            AssetDatabase.CreateFolder(TempFolder, "ValidControl");
            string okMatPath = okSub + "/ValidLit.mat";
            Shader litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            var okMat = new Material(litShader);
            AssetDatabase.CreateAsset(okMat, okMatPath);
            AssetDatabase.SaveAssets();
            string okPrefab = okSub + "/ValidSphere.prefab";
            GameObject goValid = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            try
            {
                goValid.GetComponent<MeshRenderer>().sharedMaterial = okMat;
                PrefabUtility.SaveAsPrefabAsset(goValid, okPrefab);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(goValid);
            }
            string okUss = okSub + "/ValidStyle.uss";
            File.WriteAllText(ToFullPath(okUss), ".ok { opacity: 1; }\n", Encoding.UTF8);
            string okUxml = okSub + "/ValidPanel.uxml";
            File.WriteAllText(ToFullPath(okUxml),
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "  <Style src=\"ValidStyle.uss\" />\n" +
                "  <ui:Label text=\"@building.core.name\" />\n" +
                "</ui:UXML>\n",
                Encoding.UTF8);
            AssetDatabase.SaveAssets();

            // 执行负向断言
            List<AuditFinding> negPrefabs = ScanPrefabs(TempFolder, applyKnownBaseline: false, out _);
            Expect(negPrefabs.Any(f => f.AssetPath == missingScriptPrefab && f.Category == "MissingScript"),
                "负向：构造缺脚本 Prefab，审计必报 MissingScript");
            Expect(negPrefabs.Any(f => f.AssetPath == nullRefsPrefab && f.Detail.Contains("MeshFilter.sharedMesh")),
                "负向：构造空 MeshFilter.sharedMesh Prefab，审计必报 NullCriticalRef");
            Expect(negPrefabs.Any(f => f.AssetPath == nullRefsPrefab && f.Detail.Contains("sharedMaterials[0]")),
                "负向：构造空 MeshRenderer.sharedMaterials[0] Prefab，审计必报 NullCriticalRef");
            Expect(negPrefabs.Any(f => f.AssetPath == brokenGuidPrefab && f.Category == "BrokenGuid"),
                "负向：构造断链 GUID Prefab，审计必报 BrokenGuid");

            List<AuditFinding> negScenes = ScanScenes(TempFolder, applyKnownBaseline: false, out _);
            Expect(negScenes.Any(f => f.AssetPath == brokenScene && f.Category == "MissingScript")
                && negScenes.Any(f => f.AssetPath == brokenScene && f.Category == "BrokenGuid"),
                "负向：构造缺脚本 + 断链 GUID Scene，审计必同时报出");

            List<AuditFinding> negUi = ScanUiAssets(TempFolder, checkLocKeys: true, out _, out _);
            Expect(negUi.Count(f => f.AssetPath == brokenUxml && f.Category == "UxmlBrokenRef") == 2,
                "负向：构造断链 UXML（<Style> + <Template>），审计必报 2 条 UxmlBrokenRef");
            Expect(negUi.Any(f => f.AssetPath == brokenUxml && f.Category == "MissingLocKey"),
                "负向：构造缺失 @key UXML，审计必报 MissingLocKey");
            Expect(negUi.Count(f => f.AssetPath == brokenUss && f.Category == "UssBrokenRef") == 2,
                "负向：构造断链 USS（@import + url()），审计必报 2 条 UssBrokenRef");

            // 配置表资源校验负向与对照
            HashSet<string> iconPool = CollectBasenames(IconsRoot, ".png");
            HashSet<string> audioPool = CollectBasenames(AudiosRoot, null);
            var negCfg = new List<AuditFinding>();
            bool badIconOk = ValidateConfigAssetRef("NegTable", "row1", "icon", "icon_nonexistent_fg15_neg", iconPool, negCfg);
            bool badAudioOk = ValidateConfigAssetRef("NegTable", "row1", "sfx", "sfx_nonexistent_fg15_neg", audioPool, negCfg);
            bool goodIconOk = ValidateConfigAssetRef("NegTable", "row2", "icon", "icon_chassis_wheel", iconPool, negCfg);
            bool goodAudioOk = ValidateConfigAssetRef("NegTable", "row2", "sfx", "sfx_ui_deny", audioPool, negCfg);
            Expect(!badIconOk && !badAudioOk && negCfg.Count == 2 && goodIconOk && goodAudioOk,
                "负向 + 对照：不存在的配置图标/音频必报（2/2），真实存在的图标/音频通过");

            // 合法对照资产 0 误报
            List<AuditFinding> okPrefabRes = ScanPrefabs(okSub, applyKnownBaseline: false, out _);
            List<AuditFinding> okUiRes = ScanUiAssets(okSub, checkLocKeys: true, out _, out _);
            Expect(okPrefabRes.Count == 0 && okUiRes.Count == 0,
                $"对照：合法 Prefab 与合法 UXML/USS 扫描 0 误报（实际 Prefab={okPrefabRes.Count}, UI={okUiRes.Count}）");
        }

        // ── 底层 YAML 与路径辅助方法 ─────────────────────────────────────────

        private static void ScanYamlFile(string assetPath, string fullPath, bool applyKnownBaseline, List<AuditFinding> findings, HashSet<string> recordedKeys)
        {
            if (!File.Exists(fullPath))
            {
                return;
            }
            string text = File.ReadAllText(fullPath, Encoding.UTF8);
            if (!text.StartsWith("%YAML", StringComparison.Ordinal))
            {
                return;
            }

            int lineNo = 0;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNo++;
                    Match sm = ScriptLineRegex.Match(line);
                    if (sm.Success)
                    {
                        string fileId = sm.Groups[1].Value;
                        string scriptGuid = sm.Groups[2].Success ? sm.Groups[2].Value : string.Empty;
                        if (fileId == "0" || string.IsNullOrEmpty(scriptGuid) || !IsGuidValid(scriptGuid))
                        {
                            string key = $"{assetPath}|MissingScript|L{lineNo}";
                            if (recordedKeys.Add(key))
                            {
                                findings.Add(new AuditFinding("MissingScript", assetPath,
                                    $"YAML 第 {lineNo} 行 m_Script 缺失或 GUID 无效（{scriptGuid}）"));
                            }
                        }
                        continue;
                    }

                    foreach (Match gm in GuidRefRegex.Matches(line))
                    {
                        string guid = gm.Groups[2].Value;
                        if (IsGuidValid(guid))
                        {
                            continue;
                        }
                        string baselineKey = $"{assetPath}|{guid}";
                        if (applyKnownBaseline && KnownRegisteredPrefabBrokenGuids.TryGetValue(baselineKey, out string note))
                        {
                            if (recordedKeys.Add(baselineKey))
                            {
                                findings.Add(new AuditFinding("BrokenGuid", assetPath, $"YAML 第 {lineNo} 行引用不存在的 GUID {guid}", true, note));
                            }
                        }
                        else if (recordedKeys.Add($"{assetPath}|BrokenGuid|{guid}|L{lineNo}"))
                        {
                            findings.Add(new AuditFinding("BrokenGuid", assetPath, $"YAML 第 {lineNo} 行引用不存在的 GUID {guid}"));
                        }
                    }
                }
            }

            // 针对 .unity 场景额外检查显式空关键组件字段（Prefab 已由对象层检查）
            if (assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                string[] blocks = text.Split(new[] { "--- !u!" }, StringSplitOptions.None);
                for (int i = 1; i < blocks.Length; i++)
                {
                    string blk = blocks[i];
                    if (blk.StartsWith("33 ", StringComparison.Ordinal) && Regex.IsMatch(blk, @"^\s*m_Mesh:\s*\{fileID:\s*0\}", RegexOptions.Multiline))
                    {
                        findings.Add(new AuditFinding("NullCriticalRef", assetPath, "场景中存在 MeshFilter.m_Mesh 为空"));
                    }
                    else if ((blk.StartsWith("23 ", StringComparison.Ordinal) || blk.StartsWith("137 ", StringComparison.Ordinal))
                        && (Regex.IsMatch(blk, @"^\s*m_Materials:\s*\[\s*\]", RegexOptions.Multiline)
                            || Regex.IsMatch(blk, @"m_Materials:\r?\n(?:\s+-\s+\{[^\n]+\}\r?\n)*\s+-\s+\{fileID:\s*0\}", RegexOptions.Multiline)))
                    {
                        findings.Add(new AuditFinding("NullCriticalRef", assetPath, "场景中存在 Renderer.m_Materials 为空或含空槽"));
                    }
                    else if (blk.StartsWith("114 ", StringComparison.Ordinal) && blk.Contains("sourceAsset:"))
                    {
                        if (Regex.IsMatch(blk, @"^\s*sourceAsset:\s*\{fileID:\s*0\}", RegexOptions.Multiline))
                        {
                            findings.Add(new AuditFinding("NullCriticalRef", assetPath, "场景中存在 UIDocument.sourceAsset 为空"));
                        }
                        if (Regex.IsMatch(blk, @"^\s*m_PanelSettings:\s*\{fileID:\s*0\}", RegexOptions.Multiline))
                        {
                            findings.Add(new AuditFinding("NullCriticalRef", assetPath, "场景中存在 UIDocument.m_PanelSettings 为空"));
                        }
                    }
                }
            }
        }

        private static void ScanYamlGuidsOnly(string assetPath, string fullPath, List<AuditFinding> findings)
        {
            if (!File.Exists(fullPath))
            {
                return;
            }
            int lineNo = 0;
            foreach (string line in File.ReadLines(fullPath, Encoding.UTF8))
            {
                lineNo++;
                foreach (Match gm in GuidRefRegex.Matches(line))
                {
                    string guid = gm.Groups[2].Value;
                    if (!IsGuidValid(guid))
                    {
                        findings.Add(new AuditFinding("BrokenGuid", assetPath, $"第 {lineNo} 行引用不存在的 GUID {guid}"));
                    }
                }
            }
        }

        private static bool IsGuidValid(string guid)
        {
            if (string.IsNullOrEmpty(guid))
            {
                return false;
            }
            if (BuiltinGuids.Contains(guid))
            {
                return true;
            }
            string assetPath = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(assetPath))
            {
                return false;
            }
            if (assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                string full = ToFullPath(assetPath);
                return File.Exists(full) || Directory.Exists(full);
            }
            return true;
        }

        private static bool TryResolveUiRef(string src, string currentFileFullPath, out bool isBuiltin, out string targetFullPath)
        {
            isBuiltin = false;
            targetFullPath = null;
            if (string.IsNullOrWhiteSpace(src))
            {
                return false;
            }
            string trimmed = src.Trim();
            if (trimmed.StartsWith("unity-theme://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("resource:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                isBuiltin = true;
                return true;
            }
            if (trimmed.StartsWith("project://database/", StringComparison.OrdinalIgnoreCase))
            {
                string rel = trimmed.Substring("project://database/".Length);
                int q = rel.IndexOf('?');
                if (q >= 0)
                {
                    rel = rel.Substring(0, q);
                }
                rel = Uri.UnescapeDataString(rel).TrimStart('/');
                targetFullPath = ToFullPath(rel);
                return true;
            }
            if (trimmed.StartsWith("/Assets/", StringComparison.OrdinalIgnoreCase))
            {
                targetFullPath = ToFullPath(StripQueryAndFragment(trimmed.Substring(1)));
                return true;
            }
            if (trimmed.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                targetFullPath = ToFullPath(StripQueryAndFragment(trimmed));
                return true;
            }
            string clean = StripQueryAndFragment(trimmed);
            string dir = Path.GetDirectoryName(currentFileFullPath) ?? ProjectRoot();
            targetFullPath = Path.GetFullPath(Path.Combine(dir, clean));
            return true;
        }

        private static string StripQueryAndFragment(string s)
        {
            int idx = s.IndexOfAny(new[] { '?', '#' });
            return idx >= 0 ? s.Substring(0, idx) : s;
        }

        private static List<string> EnumerateAssetFiles(string rootFolder, string extension)
        {
            string fullRoot = ToFullPath(rootFolder);
            if (!Directory.Exists(fullRoot))
            {
                return new List<string>();
            }
            string projectRoot = ProjectRoot();
            var result = new List<string>();
            foreach (string file in Directory.EnumerateFiles(fullRoot, "*" + extension, SearchOption.AllDirectories))
            {
                string rel = file.Substring(projectRoot.Length + 1).Replace('\\', '/');
                if (IsExcludedPath(rel))
                {
                    continue;
                }
                // 扫描正式工程目录时排除本审计自身临时目录；显式扫描临时目录时不排除
                if (!rootFolder.StartsWith(TempFolder, StringComparison.OrdinalIgnoreCase)
                    && rel.StartsWith(TempFolder + "/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                result.Add(rel);
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static bool IsExcludedPath(string assetPath)
        {
            if (ExcludedPrefixes.Any(p => assetPath.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            string[] segs = assetPath.Split('/');
            for (int i = 0; i < segs.Length - 1; i++)
            {
                string seg = segs[i];
                if (seg.StartsWith(".", StringComparison.Ordinal) || seg.EndsWith("~", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static HashSet<string> CollectBasenames(string rootFolder, string requiredExtension)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string fullRoot = ToFullPath(rootFolder);
            if (!Directory.Exists(fullRoot))
            {
                return set;
            }
            foreach (string file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (requiredExtension != null && !file.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                set.Add(Path.GetFileNameWithoutExtension(file));
            }
            return set;
        }

        private static string GetHierarchyPath(Transform root, Transform target)
        {
            if (target == root)
            {
                return root.name;
            }
            var parts = new Stack<string>();
            Transform cur = target;
            while (cur != null && cur != root)
            {
                parts.Push(cur.name);
                cur = cur.parent;
            }
            parts.Push(root.name);
            return string.Join("/", parts);
        }

        private static string ProjectRoot() => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string ToFullPath(string assetPath) =>
            Path.GetFullPath(Path.Combine(ProjectRoot(), assetPath.Replace('/', Path.DirectorySeparatorChar)));

        private static void DeleteTemp()
        {
            if (AssetDatabase.IsValidFolder(TempFolder))
            {
                AssetDatabase.DeleteAsset(TempFolder);
            }
            string full = ToFullPath(TempFolder);
            if (Directory.Exists(full))
            {
                Directory.Delete(full, true);
            }
            string meta = full + ".meta";
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }
        }

        private static void WriteOptionalReport(StringBuilder report)
        {
            string outPath = Environment.GetEnvironmentVariable("BINGAMES_STATIC_AUDIT_OUT");
            if (!string.IsNullOrEmpty(outPath))
            {
                File.WriteAllText(outPath, report.ToString(), Encoding.UTF8);
            }
        }

        private static string FormatSamples(List<AuditFinding> list)
        {
            if (list == null || list.Count == 0)
            {
                return string.Empty;
            }
            return "：" + string.Join("；", list.Take(8).Select(x => x.ToString()));
        }

        private static void Expect(bool condition, string message)
        {
            if (condition)
            {
                Line("  ✓ " + message);
            }
            else
            {
                Fail(message);
            }
        }

        private static void Fail(string message)
        {
            _fail++;
            Line("  ✗ " + message);
        }

        private static void Line(string text) => _report.AppendLine(text);
    }
}
