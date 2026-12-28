// PL-ART-01 / M2 诊断检查器：实时查看 ArtViewFactory 解析记录、三段键、回退原因与定位实体。
using System;
using System.Collections.Generic;
using GameLogic.View.Presentation.Art;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    public sealed class ArtResolveInspector : EditorWindow
    {
        private bool _onlyFallbackOrFailed;
        private string _search = string.Empty;
        private Vector2 _scroll;
        private ArtViewFactory.DiagnosticRecord _selected;

        [MenuItem("QA/表现泳道/美术解析检查器")]
        public static void Open()
        {
            var window = GetWindow<ArtResolveInspector>("美术解析检查器");
            window.minSize = new Vector2(820f, 380f);
            window.Show();
        }

        private void OnGUI()
        {
            IReadOnlyList<ArtViewFactory.DiagnosticRecord> records = ArtViewFactory.Records;
            int activeCount = 0;
            int fallbackCount = 0;
            for (int i = 0; i < records.Count; i++)
            {
                ArtViewFactory.DiagnosticRecord r = records[i];
                if (r == null) continue;
                if (IsFallbackOrFailed(r)) fallbackCount++;
                else if (string.Equals(r.Status, "Active", StringComparison.Ordinal)) activeCount++;
            }

            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label(
                    $"pl.art: {(PresentationArt.IsEnabled ? "开" : "关")} | 世代: {ArtViewFactory.WorldGeneration} | 总计: {records.Count} | 已装配: {activeCount} | 回退/失败: {fallbackCount}",
                    EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                _onlyFallbackOrFailed = GUILayout.Toggle(_onlyFallbackOrFailed, "仅显示回退/失败", EditorStyles.toolbarButton);
                if (GUILayout.Button("刷新", EditorStyles.toolbarButton, GUILayout.Width(52f)))
                {
                    Repaint();
                }
                if (GUILayout.Button("清空记录", EditorStyles.toolbarButton, GUILayout.Width(68f)))
                {
                    ArtViewFactory.ClearDiagnostics();
                    _selected = null;
                    Repaint();
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("搜索", GUILayout.Width(34f));
                _search = EditorGUILayout.TextField(_search ?? string.Empty);
                if (GUILayout.Button("×", GUILayout.Width(22f)))
                {
                    _search = string.Empty;
                    GUI.FocusControl(null);
                }
            }

            if (ArtViewFactory.ContentMap != null && !ArtViewFactory.ContentMap.IsValid)
            {
                EditorGUILayout.HelpBox(
                    $"当前映射表不可用：{ArtViewFactory.ContentMap.ErrorReason} — {ArtViewFactory.ContentMap.ErrorDetail}",
                    MessageType.Warning);
            }

            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                GUILayout.Label("实体", EditorStyles.boldLabel, GUILayout.Width(170f));
                GUILayout.Label("内容 ID", EditorStyles.boldLabel, GUILayout.Width(150f));
                GUILayout.Label("资产 ID", EditorStyles.boldLabel, GUILayout.Width(200f));
                GUILayout.Label("挂点", EditorStyles.boldLabel, GUILayout.Width(42f));
                GUILayout.Label("三段键", EditorStyles.boldLabel, GUILayout.Width(50f));
                GUILayout.Label("状态 / 原因码", EditorStyles.boldLabel, GUILayout.MinWidth(130f));
                GUILayout.Label("操作", EditorStyles.boldLabel, GUILayout.Width(52f));
            }

            string query = (_search ?? string.Empty).Trim();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            int shown = 0;
            for (int i = 0; i < records.Count; i++)
            {
                ArtViewFactory.DiagnosticRecord r = records[i];
                if (r == null) continue;
                bool fallback = IsFallbackOrFailed(r);
                if (_onlyFallbackOrFailed && !fallback) continue;
                if (!MatchesQuery(r, query)) continue;

                shown++;
                Color prevBg = GUI.backgroundColor;
                if (ReferenceEquals(_selected, r)) GUI.backgroundColor = new Color(0.75f, 0.88f, 1f);
                else if (fallback) GUI.backgroundColor = new Color(1f, 0.85f, 0.82f);

                using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
                {
                    GUI.backgroundColor = prevBg;
                    if (GUILayout.Button(r.EntityName ?? "(null)", EditorStyles.label, GUILayout.Width(170f)))
                    {
                        _selected = r;
                    }
                    GUILayout.Label(r.ContentId ?? string.Empty, GUILayout.Width(150f));
                    GUILayout.Label(string.IsNullOrEmpty(r.AssetId) ? "-" : r.AssetId, GUILayout.Width(200f));
                    GUILayout.Label((r.Sockets != null ? r.Sockets.Length : 0).ToString(), GUILayout.Width(42f));
                    GUILayout.Label(r.PartKeyCount.ToString(), GUILayout.Width(50f));
                    string statusText = string.IsNullOrEmpty(r.ReasonCode) ? r.Status : $"{r.Status} ({r.ReasonCode})";
                    GUILayout.Label(statusText, GUILayout.MinWidth(130f));
                    using (new EditorGUI.DisabledScope(r.Target == null))
                    {
                        if (GUILayout.Button("定位", GUILayout.Width(52f)) && r.Target != null)
                        {
                            Selection.activeGameObject = r.Target;
                            EditorGUIUtility.PingObject(r.Target);
                            _selected = r;
                        }
                    }
                }
            }
            EditorGUILayout.EndScrollView();

            if (shown == 0)
            {
                EditorGUILayout.HelpBox("当前筛选条件下无解析记录。", MessageType.Info);
            }

            if (_selected != null)
            {
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    EditorGUILayout.LabelField("选中详情", EditorStyles.boldLabel);
                    string socketsText = _selected.Sockets != null && _selected.Sockets.Length > 0
                        ? string.Join(", ", _selected.Sockets)
                        : "无";
                    EditorGUILayout.LabelField("实体 → 内容 → 资产", $"{_selected.EntityName} → {_selected.ContentId} → {(string.IsNullOrEmpty(_selected.AssetId) ? "-" : _selected.AssetId)}");
                    EditorGUILayout.LabelField("类型 / MeshFilter / 三段键", $"{_selected.Kind} / {_selected.MeshFilterCount} / {_selected.PartKeyCount}");
                    EditorGUILayout.LabelField("挂点清单", socketsText);
                    if (!string.IsNullOrEmpty(_selected.Detail))
                    {
                        EditorGUILayout.LabelField("说明", _selected.Detail);
                    }
                }
            }
        }

        private static bool IsFallbackOrFailed(ArtViewFactory.DiagnosticRecord r)
        {
            return !string.Equals(r.Status, "Active", StringComparison.Ordinal)
                   && !string.Equals(r.Status, "Pending", StringComparison.Ordinal)
                   || !string.IsNullOrEmpty(r.ReasonCode);
        }

        private static bool MatchesQuery(ArtViewFactory.DiagnosticRecord r, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            return ContainsIgnoreCase(r.EntityName, query)
                   || ContainsIgnoreCase(r.ContentId, query)
                   || ContainsIgnoreCase(r.AssetId, query)
                   || ContainsIgnoreCase(r.ReasonCode, query)
                   || ContainsIgnoreCase(r.Kind, query);
        }

        private static bool ContainsIgnoreCase(string source, string query)
        {
            return !string.IsNullOrEmpty(source) && source.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
