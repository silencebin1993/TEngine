using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace BinGames.TerrainVisual.Editor
{
    /// <summary>
    /// 统一地形与星球调参台的绘制上下文，供主界面与外部扩展地形段共用一致的搜索、还原与脏标记体验。
    /// </summary>
    public sealed class TerrainTuningDrawContext
    {
        public string SearchFilter;
        public Action MarkLiveDirty;
        public Action MarkTileDirty;
        public Action MarkRegenDirty;
        public Action MarkWaterDirty;

        public bool MatchesFilter(string label, string tooltip)
        {
            if (string.IsNullOrWhiteSpace(SearchFilter)) return true;
            if (!string.IsNullOrEmpty(label) && label.IndexOf(SearchFilter, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return !string.IsNullOrEmpty(tooltip) && tooltip.IndexOf(SearchFilter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public bool DrawFloatSlider(
            UnityEngine.Object undoTarget,
            string label,
            string tooltip,
            ref float value,
            float factoryDefault,
            float min,
            float max,
            string modeTag,
            out bool resetClicked,
            float guardMin = float.NegativeInfinity,
            float guardMax = float.PositiveInfinity,
            string guardTip = null)
        {
            resetClicked = false;
            if (!MatchesFilter(label, tooltip)) return false;

            bool modified = TerrainTuningFactoryDefaults.IsModified(value, factoryDefault);
            bool changed = false;

            EditorGUILayout.BeginHorizontal();
            Color prevColor = GUI.contentColor;
            if (modified)
            {
                GUI.contentColor = new Color(1.0f, 0.86f, 0.48f);
            }
            EditorGUI.BeginChangeCheck();
            float next = EditorGUILayout.Slider(new GUIContent(label, tooltip), value, min, max);
            if (EditorGUI.EndChangeCheck())
            {
                if (undoTarget != null) Undo.RecordObject(undoTarget, "调整参数 " + label);
                value = next;
                changed = true;
            }
            GUI.contentColor = prevColor;

            GUILayout.Label(modeTag, EditorStyles.miniLabel, GUILayout.Width(58f));

            using (new EditorGUI.DisabledScope(!modified))
            {
                Color prevBg = GUI.backgroundColor;
                if (modified) GUI.backgroundColor = new Color(0.95f, 0.72f, 0.30f);
                if (GUILayout.Button(new GUIContent("↺", modified ? $"还原出厂默认值：{factoryDefault:0.###}" : "当前已是出厂默认值"), GUILayout.Width(24f), GUILayout.Height(18f)))
                {
                    if (undoTarget != null) Undo.RecordObject(undoTarget, "还原参数 " + label);
                    value = factoryDefault;
                    changed = true;
                    resetClicked = true;
                }
                GUI.backgroundColor = prevBg;
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(guardTip) && (value < guardMin || value > guardMax))
            {
                EditorGUILayout.HelpBox($"[效果提醒] {guardTip}（仍允许自由试验对比）", MessageType.Warning);
            }
            return changed;
        }

        public bool DrawIntSlider(
            UnityEngine.Object undoTarget,
            string label,
            string tooltip,
            ref int value,
            int factoryDefault,
            int min,
            int max,
            string modeTag,
            out bool resetClicked)
        {
            resetClicked = false;
            if (!MatchesFilter(label, tooltip)) return false;

            bool modified = TerrainTuningFactoryDefaults.IsModified(value, factoryDefault);
            bool changed = false;

            EditorGUILayout.BeginHorizontal();
            Color prevColor = GUI.contentColor;
            if (modified)
            {
                GUI.contentColor = new Color(1.0f, 0.86f, 0.48f);
            }
            EditorGUI.BeginChangeCheck();
            int next = EditorGUILayout.IntSlider(new GUIContent(label, tooltip), value, min, max);
            if (EditorGUI.EndChangeCheck())
            {
                if (undoTarget != null) Undo.RecordObject(undoTarget, "调整参数 " + label);
                value = next;
                changed = true;
            }
            GUI.contentColor = prevColor;

            GUILayout.Label(modeTag, EditorStyles.miniLabel, GUILayout.Width(58f));

            using (new EditorGUI.DisabledScope(!modified))
            {
                Color prevBg = GUI.backgroundColor;
                if (modified) GUI.backgroundColor = new Color(0.95f, 0.72f, 0.30f);
                if (GUILayout.Button(new GUIContent("↺", modified ? $"还原出厂默认值：{factoryDefault}" : "当前已是出厂默认值"), GUILayout.Width(24f), GUILayout.Height(18f)))
                {
                    if (undoTarget != null) Undo.RecordObject(undoTarget, "还原参数 " + label);
                    value = factoryDefault;
                    changed = true;
                    resetClicked = true;
                }
                GUI.backgroundColor = prevBg;
            }
            EditorGUILayout.EndHorizontal();
            return changed;
        }

        public bool DrawToggle(
            UnityEngine.Object undoTarget,
            string label,
            string tooltip,
            ref bool value,
            bool factoryDefault,
            string modeTag)
        {
            if (!MatchesFilter(label, tooltip)) return false;

            bool modified = TerrainTuningFactoryDefaults.IsModified(value, factoryDefault);
            bool changed = false;

            EditorGUILayout.BeginHorizontal();
            Color prevColor = GUI.contentColor;
            if (modified) GUI.contentColor = new Color(1.0f, 0.86f, 0.48f);
            EditorGUI.BeginChangeCheck();
            bool next = EditorGUILayout.ToggleLeft(new GUIContent(label, tooltip), value);
            if (EditorGUI.EndChangeCheck())
            {
                if (undoTarget != null) Undo.RecordObject(undoTarget, "切换开关 " + label);
                value = next;
                changed = true;
            }
            GUI.contentColor = prevColor;

            GUILayout.Label(modeTag, EditorStyles.miniLabel, GUILayout.Width(58f));

            using (new EditorGUI.DisabledScope(!modified))
            {
                Color prevBg = GUI.backgroundColor;
                if (modified) GUI.backgroundColor = new Color(0.95f, 0.72f, 0.30f);
                if (GUILayout.Button(new GUIContent("↺", modified ? $"还原出厂默认：{(factoryDefault ? "开启" : "关闭")}" : "当前已是出厂默认"), GUILayout.Width(24f), GUILayout.Height(18f)))
                {
                    if (undoTarget != null) Undo.RecordObject(undoTarget, "还原开关 " + label);
                    value = factoryDefault;
                    changed = true;
                }
                GUI.backgroundColor = prevBg;
            }
            EditorGUILayout.EndHorizontal();
            return changed;
        }

        public bool DrawColor(
            UnityEngine.Object undoTarget,
            string label,
            string tooltip,
            ref Color value,
            Color factoryDefault,
            string modeTag)
        {
            if (!MatchesFilter(label, tooltip)) return false;

            bool modified = TerrainTuningFactoryDefaults.IsModified(value, factoryDefault);
            bool changed = false;

            EditorGUILayout.BeginHorizontal();
            Color prevColor = GUI.contentColor;
            if (modified) GUI.contentColor = new Color(1.0f, 0.86f, 0.48f);
            EditorGUI.BeginChangeCheck();
            Color next = EditorGUILayout.ColorField(new GUIContent(label, tooltip), value);
            if (EditorGUI.EndChangeCheck())
            {
                if (undoTarget != null) Undo.RecordObject(undoTarget, "调整颜色 " + label);
                value = next;
                changed = true;
            }
            GUI.contentColor = prevColor;

            GUILayout.Label(modeTag, EditorStyles.miniLabel, GUILayout.Width(58f));

            using (new EditorGUI.DisabledScope(!modified))
            {
                Color prevBg = GUI.backgroundColor;
                if (modified) GUI.backgroundColor = new Color(0.95f, 0.72f, 0.30f);
                if (GUILayout.Button(new GUIContent("↺", modified ? "还原出厂默认颜色" : "当前已是出厂默认颜色"), GUILayout.Width(24f), GUILayout.Height(18f)))
                {
                    if (undoTarget != null) Undo.RecordObject(undoTarget, "还原颜色 " + label);
                    value = factoryDefault;
                    changed = true;
                }
                GUI.backgroundColor = prevBg;
            }
            EditorGUILayout.EndHorizontal();
            return changed;
        }
    }

    /// <summary>
    /// 扩展地形/异星地貌调参段接口：后续新增沙漠、冻土、火山或外星地形时，
    /// 只需实现此接口并调用 <see cref="TerrainBiomeTuningRegistry.RegisterSection"/> 即可自动出现在调参台目录中。
    /// </summary>
    public interface ITerrainBiomeTuningSection
    {
        string SectionId { get; }
        string DisplayTitle { get; }
        string Subtitle { get; }
        int ModifiedCount { get; }
        void DrawSection(TerrainTuningDrawContext ctx);
        void ResetSectionToFactory();
    }

    /// <summary>
    /// 扩展地形调参段静态注册表（支持即插即用，无重复注册）。
    /// </summary>
    public static class TerrainBiomeTuningRegistry
    {
        private static readonly List<ITerrainBiomeTuningSection> RegisteredSections = new List<ITerrainBiomeTuningSection>();

        public static IReadOnlyList<ITerrainBiomeTuningSection> Sections => RegisteredSections;

        public static void RegisterSection(ITerrainBiomeTuningSection section)
        {
            if (section == null || string.IsNullOrEmpty(section.SectionId)) return;
            for (int i = 0; i < RegisteredSections.Count; i++)
            {
                if (RegisteredSections[i].SectionId == section.SectionId)
                {
                    RegisteredSections[i] = section;
                    return;
                }
            }
            RegisteredSections.Add(section);
        }

        public static void UnregisterSection(string sectionId)
        {
            if (string.IsNullOrEmpty(sectionId)) return;
            for (int i = RegisteredSections.Count - 1; i >= 0; i--)
            {
                if (RegisteredSections[i].SectionId == sectionId)
                {
                    RegisteredSections.RemoveAt(i);
                }
            }
        }

        public static void Clear()
        {
            RegisteredSections.Clear();
        }
    }
}
