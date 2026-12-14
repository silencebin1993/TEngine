using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameLogic.ArtBinding;
using UnityEditor;
using UnityEngine;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>轻量单行输入弹窗：用于图片自定义重命名与零件框创建/改名。</summary>
    internal sealed class FeatureArtInputDialog : EditorWindow
    {
        string _label, _value;
        Action<string> _onSubmit;
        bool _focused;

        public static void Show(string title, string label, string initialValue, Action<string> onSubmit)
        {
            var win = CreateInstance<FeatureArtInputDialog>();
            win.titleContent = new GUIContent(title);
            win._label = label ?? "";
            win._value = initialValue ?? "";
            win._onSubmit = onSubmit;
            win.minSize = new Vector2(360f, 118f);
            win.maxSize = new Vector2(460f, 128f);
            win.ShowUtility();
        }

        void OnGUI()
        {
            var evt = Event.current;
            if (evt.type == EventType.KeyDown && evt.keyCode == KeyCode.Escape)
            {
                Close();
                evt.Use();
                return;
            }
            var enterPressed = evt.type == EventType.KeyDown &&
                               (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter);

            EditorGUILayout.Space(8);
            if (!string.IsNullOrEmpty(_label)) EditorGUILayout.LabelField(_label);
            GUI.SetNextControlName("FeatureArtInputField");
            _value = EditorGUILayout.TextField(_value);
            if (!_focused)
            {
                _focused = true;
                EditorGUI.FocusTextInControl("FeatureArtInputField");
            }

            EditorGUILayout.Space(8);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("取消", GUILayout.Width(72)))
                {
                    Close();
                    return;
                }
                using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_value)))
                {
                    if (GUILayout.Button("确定", GUILayout.Width(72)) || enterPressed)
                    {
                        var val = (_value ?? "").Trim();
                        if (!string.IsNullOrEmpty(val))
                        {
                            var cb = _onSubmit;
                            Close();
                            cb?.Invoke(val);
                            return;
                        }
                    }
                }
            }
        }
    }

    /// <summary>对象页里的「素材库」折叠块：视图格、零件拆分序列化框、自定义命名、待分配管理、模型采用与管线摘要。</summary>
    internal static class FeatureArtHubPanel
    {
        static readonly HashSet<string> Closed = new HashSet<string>();
        static readonly HashSet<string> ExtraViewsOpen = new HashSet<string>();
        static readonly HashSet<string> PartSlotsClosed = new HashSet<string>();
        static readonly HashSet<string> UnsortedClosed = new HashSet<string>();

        static readonly (string key, string label)[] MainViewSlots =
        {
            ("concept", "概念图"),
            ("front", "正面"),
            ("back", "背面"),
            ("left", "左视"),
            ("right", "右视"),
        };

        static readonly (string key, string label)[] ExtraViewSlots =
        {
            ("045", "045 斜前"),
            ("225", "225 斜后"),
            ("top", "俯视"),
            ("bottom", "仰视"),
        };

        static readonly string[] DefaultBatchParts = { "主车体", "炮塔", "行走履带", "武器组件", "护裙装甲" };

        internal static string Chip(HubNodeSummary s) =>
            s == null
                ? "无素材"
                : $"概念{s.concept} 视图{s.views.Count} 零件{s.partImages} 模型{s.models}" + (s.unsorted > 0 ? $" 待分{s.unsorted}" : "");

        public static void Draw(FeatureArtNode node, FeatureArtSlot slot)
        {
            var s = FeatureArtHub.Summary(node.id);
            var open = !Closed.Contains(node.id);
            var head = "素材库（与网页版实时同步）  " + Chip(s);
            var now = EditorGUILayout.Foldout(open, head, true);
            if (now != open) { if (now) Closed.Remove(node.id); else Closed.Add(node.id); }
            if (!now) return;

            using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
            {
                if (GUILayout.Button("在网页中打开")) FeatureArtHub.OpenWeb(node.id);
                if (GUILayout.Button("打开素材目录")) FeatureArtHub.OpenFolder("assets/" + node.id);
                if (GUILayout.Button("复制 Flow 拆图词")) Copy(node.id, "split");
                if (GUILayout.Button("复制关键词")) Copy(node.id, "self");
                if (GUILayout.Button("复制整支词")) Copy(node.id, "branch");
            }

            if (!FeatureArtHub.Up)
            {
                using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox, GUILayout.Width(FeatureArtGui.Width)))
                {
                    EditorGUILayout.LabelField("后台服务未启动（拖图 / 改名 / 建零件框时会自动拉起，也可手动先启动）。", EditorStyles.miniLabel);
                    if (GUILayout.Button("启动服务", EditorStyles.miniButton, GUILayout.Width(72))) FeatureArtHub.StartServer();
                }
            }
            else if (FeatureArtHub.IsOldApi)
            {
                using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox, GUILayout.Width(FeatureArtGui.Width)))
                {
                    EditorGUILayout.LabelField($"后台服务版本偏旧（API v{FeatureArtHub.ApiVersion}，需 v{FeatureArtHub.ExpectedApiVersion}）。", EditorStyles.miniLabel);
                    if (GUILayout.Button("升级重启", EditorStyles.miniButton, GUILayout.Width(72)))
                    {
                        if (!FeatureArtHub.RestartServerViaLauncher(out var err))
                            EditorUtility.DisplayDialog("升级重启", err, "好");
                        GUIUtility.ExitGUI();
                    }
                }
            }

            var man = FeatureArtHub.Manifest(node.id) ?? new HubManifest();

            DrawViewSlots(node, man);
            EditorGUILayout.Space(4);
            DrawPartSlots(node, man);

            var unsorted = man.images.Where(i => i.role == "unsorted").OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
            if (unsorted.Count > 0)
            {
                EditorGUILayout.Space(4);
                DrawUnsortedSection(node, man, unsorted);
            }

            EditorGUILayout.Space(4);
            DrawModelsAndPipeline(node, slot, man);
        }

        // ───────────── 1. 概念图与多视角格子 ─────────────
        static void DrawViewSlots(FeatureArtNode node, HubManifest man)
        {
            var cellW = Mathf.Clamp(Mathf.Floor((FeatureArtGui.Width - 28f) / 5f), 68f, 114f);
            using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
            {
                foreach (var (key, label) in MainViewSlots)
                    DrawSlotBox(node, man, key, label, cellW, isPart: false);
            }

            var extraImagesCount = man.images.Count(i => i.role == "view" && ExtraViewSlots.Any(e => e.key == i.view));
            var showExtra = ExtraViewsOpen.Contains(node.id) || extraImagesCount > 0;
            var extraTitle = extraImagesCount > 0 ? $"更多视角（045 / 225 / 俯视 / 仰视 · {extraImagesCount} 张）" : "更多视角（045 / 225 / 俯视 / 仰视）";
            var nextExtra = EditorGUILayout.Foldout(showExtra, extraTitle, true);
            if (nextExtra != showExtra)
            {
                if (nextExtra) ExtraViewsOpen.Add(node.id);
                else ExtraViewsOpen.Remove(node.id);
            }
            if (nextExtra)
            {
                var extraW = Mathf.Clamp(Mathf.Floor((FeatureArtGui.Width - 24f) / 4f), 68f, 114f);
                using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
                {
                    foreach (var (key, label) in ExtraViewSlots)
                        DrawSlotBox(node, man, key, label, extraW, isPart: false);
                }
            }
        }

        // ───────────── 2. 零件拆分序列化图片框 ─────────────
        static void DrawPartSlots(FeatureArtNode node, HubManifest man)
        {
            var slots = man.partSlots ?? new List<HubPartSlot>();
            var filled = slots.Count(ps => man.images.Any(i => i.role == "part" && i.view == ps.id));
            var open = !PartSlotsClosed.Contains(node.id);

            using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
            {
                var now = EditorGUILayout.Foldout(open, $"零件拆分（序列化）  已配图 {filled}/{slots.Count}", true);
                if (now != open) { if (now) PartSlotsClosed.Remove(node.id); else PartSlotsClosed.Add(node.id); }
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("常用 5 件", EditorStyles.miniButton, GUILayout.Width(72)))
                {
                    if (!FeatureArtHub.PartSlotAddBatch(node.id, DefaultBatchParts, out var added, out var err))
                        EditorUtility.DisplayDialog("常用拆件", err, "好");
                    else if (added == 0)
                        EditorUtility.DisplayDialog("常用拆件", "常用 5 个零件框都已经存在。", "好");
                    GUIUtility.ExitGUI();
                }
                if (GUILayout.Button("+ 新增零件框", EditorStyles.miniButton, GUILayout.Width(86)))
                {
                    FeatureArtInputDialog.Show("新增零件拆分框", "输入零件名称（如：炮塔、左履带、武器组件）：", "", name =>
                    {
                        if (!FeatureArtHub.PartSlotAdd(node.id, name, out _, out var err))
                            EditorUtility.DisplayDialog("新增零件框失败", err, "好");
                    });
                }
            }

            if (PartSlotsClosed.Contains(node.id)) return;

            var cols = Mathf.Clamp(Mathf.FloorToInt((FeatureArtGui.Width - 8f) / 118f), 2, 4);
            var cellW = Mathf.Clamp(Mathf.Floor((FeatureArtGui.Width - 10f * cols) / cols), 86f, 150f);
            var totalItems = slots.Count + 1; // 末尾保留 "+ 拖图新建零件框"
            for (var start = 0; start < totalItems; start += cols)
            {
                using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
                {
                    for (var col = 0; col < cols; col++)
                    {
                        var idx = start + col;
                        if (idx < slots.Count)
                        {
                            DrawPartSlotCard(node, man, slots, idx, cellW);
                        }
                        else if (idx == slots.Count)
                        {
                            DrawCreatePartDropCard(node, slots.Count + 1, cellW);
                        }
                    }
                    GUILayout.FlexibleSpace();
                }
            }
        }

        static void DrawPartSlotCard(FeatureArtNode node, HubManifest man, List<HubPartSlot> slots, int idx, float cellW)
        {
            var ps = slots[idx];
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox, GUILayout.Width(cellW + 8f)))
            {
                using (new EditorGUILayout.HorizontalScope(GUILayout.Width(cellW)))
                {
                    GUILayout.Label($"#{idx + 1:00}", EditorStyles.miniBoldLabel, GUILayout.Width(24));
                    if (GUILayout.Button(new GUIContent(ps.name, "点击修改零件框名称"), EditorStyles.miniButtonLeft, GUILayout.MinWidth(32)))
                    {
                        FeatureArtInputDialog.Show("重命名零件框", "零件名称：", ps.name, newName =>
                        {
                            if (!FeatureArtHub.PartSlotRename(node.id, ps.id, newName, out var err))
                                EditorUtility.DisplayDialog("重命名零件框失败", err, "好");
                        });
                    }
                    using (new EditorGUI.DisabledScope(idx == 0))
                    {
                        if (GUILayout.Button("◀", EditorStyles.miniButtonMid, GUILayout.Width(18)))
                        {
                            var ids = slots.Select(s => s.id).ToList();
                            (ids[idx - 1], ids[idx]) = (ids[idx], ids[idx - 1]);
                            if (!FeatureArtHub.PartSlotReorder(node.id, ids, out var err))
                                EditorUtility.DisplayDialog("调序失败", err, "好");
                            GUIUtility.ExitGUI();
                        }
                    }
                    using (new EditorGUI.DisabledScope(idx >= slots.Count - 1))
                    {
                        if (GUILayout.Button("▶", EditorStyles.miniButtonMid, GUILayout.Width(18)))
                        {
                            var ids = slots.Select(s => s.id).ToList();
                            (ids[idx], ids[idx + 1]) = (ids[idx + 1], ids[idx]);
                            if (!FeatureArtHub.PartSlotReorder(node.id, ids, out var err))
                                EditorUtility.DisplayDialog("调序失败", err, "好");
                            GUIUtility.ExitGUI();
                        }
                    }
                    if (GUILayout.Button("×", EditorStyles.miniButtonRight, GUILayout.Width(18)))
                    {
                        var count = man.images.Count(i => i.role == "part" && i.view == ps.id);
                        var tip = count > 0
                            ? $"删除「{ps.name}」？\n里面的 {count} 张图会退回「待分配视角」，不会删除文件。"
                            : $"删除零件框「{ps.name}」？";
                        if (EditorUtility.DisplayDialog("删除零件框", tip, "删除", "取消"))
                        {
                            if (!FeatureArtHub.PartSlotDelete(node.id, ps.id, out _, out var err))
                                EditorUtility.DisplayDialog("删除失败", err, "好");
                            GUIUtility.ExitGUI();
                        }
                    }
                }
                DrawSlotBox(node, man, "part:" + ps.id, ps.name, cellW, isPart: true);
            }
        }

        static void DrawCreatePartDropCard(FeatureArtNode node, int nextSeq, float cellW)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox, GUILayout.Width(cellW + 8f)))
            {
                GUILayout.Label($"#{nextSeq:00} 新建框", EditorStyles.miniLabel, GUILayout.Width(cellW));
                var r = GUILayoutUtility.GetRect(cellW, cellW, GUILayout.Width(cellW), GUILayout.Height(cellW));
                EditorGUI.DrawRect(r, new Color(0.18f, 0.45f, 0.85f, 0.08f));
                DrawDashedBorder(r, new Color(0.35f, 0.65f, 1f, 0.45f));
                GUI.Label(r, "+ 拖图到这里\n或点击新建", EditorStyles.centeredGreyMiniLabel);

                HandleDropOnRect(r, files =>
                {
                    var seq = nextSeq;
                    foreach (var f in files)
                    {
                        var stem = Path.GetFileNameWithoutExtension(f);
                        var partName = string.IsNullOrWhiteSpace(stem) ? $"零件 #{seq}" : stem;
                        seq++;
                        if (!FeatureArtHub.PartSlotAdd(node.id, partName, out var created, out var err) || created == null)
                        {
                            EditorUtility.DisplayDialog("新建零件框失败", err ?? "创建失败", "好");
                            break;
                        }
                        if (!FeatureArtHub.UploadImageFile(node.id, f, "part:" + created.id, out var upErr))
                        {
                            EditorUtility.DisplayDialog("上传图片失败", upErr, "好");
                        }
                    }
                });

                var evt = Event.current;
                if (evt.type == EventType.MouseDown && evt.button == 0 && r.Contains(evt.mousePosition))
                {
                    evt.Use();
                    FeatureArtInputDialog.Show("新建零件拆分框", "输入零件名称：", "", name =>
                    {
                        if (!FeatureArtHub.PartSlotAdd(node.id, name, out _, out var err))
                            EditorUtility.DisplayDialog("新增零件框失败", err, "好");
                    });
                }
            }
        }

        // ───────────── 通用槽位框（视图 / 零件共用） ─────────────
        static void DrawSlotBox(FeatureArtNode node, HubManifest man, string slotKey, string label, float cellW, bool isPart)
        {
            var (role, view) = FeatureArtHub.SlotToRoleView(slotKey);
            var imgs = man.images.Where(i => i.role == role && (i.view ?? "") == view).ToList();
            var picked = imgs.FirstOrDefault(i => i.picked) ?? imgs.LastOrDefault();

            using (new EditorGUILayout.VerticalScope(GUILayout.Width(cellW)))
            {
                if (!isPart)
                {
                    var head = imgs.Count > 1 ? $"{label} ×{imgs.Count}" : label;
                    GUILayout.Label(head, EditorStyles.centeredGreyMiniLabel, GUILayout.Width(cellW));
                }

                var r = GUILayoutUtility.GetRect(cellW, cellW, GUILayout.Width(cellW), GUILayout.Height(cellW));
                EditorGUI.DrawRect(r, new Color(0, 0, 0, 0.25f));
                if (picked != null)
                {
                    var tex = FeatureArtHub.Thumb(picked.file);
                    if (tex != null) GUI.DrawTexture(r, tex, ScaleMode.ScaleToFit);
                    else GUI.Label(r, "加载中…", EditorStyles.centeredGreyMiniLabel);

                    var captionRect = new Rect(r.x, r.yMax - 16f, r.width, 16f);
                    EditorGUI.DrawRect(captionRect, new Color(0, 0, 0, 0.6f));
                    GUI.Label(captionRect, new GUIContent(picked.DisplayName, picked.DisplayName),
                        new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = Color.white }, alignment = TextAnchor.MiddleCenter });
                }
                else
                {
                    DrawDashedBorder(r, new Color(1f, 1f, 1f, 0.2f));
                    GUI.Label(r, "+ 拖图/选图", EditorStyles.centeredGreyMiniLabel);
                }

                HandleDropOnRect(r, files =>
                {
                    foreach (var f in files)
                    {
                        if (!FeatureArtHub.UploadImageFile(node.id, f, slotKey, out var err))
                            EditorUtility.DisplayDialog("上传图片", err, "好");
                    }
                });

                var evt = Event.current;
                if (evt.type == EventType.MouseDown && r.Contains(evt.mousePosition))
                {
                    evt.Use();
                    if (picked != null)
                        ShowImageMenu(node, man, picked, slotKey);
                    else
                        PickLocalAndUpload(node.id, slotKey);
                }

                if (imgs.Count > 1)
                {
                    using (new EditorGUILayout.HorizontalScope(GUILayout.Width(cellW)))
                    {
                        for (var i = 0; i < imgs.Count; i++)
                        {
                            var cand = imgs[i];
                            var tag = cand.picked ? $"*{i + 1}" : $"{i + 1}";
                            if (GUILayout.Button(new GUIContent(tag, cand.DisplayName), EditorStyles.miniButton, GUILayout.MinWidth(20)))
                            {
                                if (!cand.picked)
                                {
                                    if (!FeatureArtHub.PickImage(node.id, cand.id, out var err))
                                        EditorUtility.DisplayDialog("切换选中图", err, "好");
                                    GUIUtility.ExitGUI();
                                }
                            }
                        }
                    }
                }
            }
        }

        // ───────────── 3. 待分配视角管理 ─────────────
        static void DrawUnsortedSection(FeatureArtNode node, HubManifest man, List<HubImage> unsorted)
        {
            var open = !UnsortedClosed.Contains(node.id);
            using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
            {
                var now = EditorGUILayout.Foldout(open, $"待分配视角 ({unsorted.Count})", true);
                if (now != open) { if (now) UnsortedClosed.Remove(node.id); else UnsortedClosed.Add(node.id); }
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("按顺序填充空视角", EditorStyles.miniButton, GUILayout.Width(118)))
                {
                    if (!FeatureArtHub.FillOrder(node.id, out var filled, out var err))
                        EditorUtility.DisplayDialog("按顺序填充", err, "好");
                    else
                        EditorUtility.DisplayDialog("按顺序填充", filled > 0 ? $"已按顺序填充 {filled} 张。" : "概念/正/背/左/右均已填满。", "好");
                    GUIUtility.ExitGUI();
                }
            }
            if (UnsortedClosed.Contains(node.id)) return;

            var cols = Mathf.Clamp(Mathf.FloorToInt((FeatureArtGui.Width - 8f) / 108f), 2, 5);
            var cellW = Mathf.Clamp(Mathf.Floor((FeatureArtGui.Width - 10f * cols) / cols), 76f, 120f);
            for (var start = 0; start < unsorted.Count; start += cols)
            {
                using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
                {
                    for (var col = 0; col < cols && start + col < unsorted.Count; col++)
                    {
                        var img = unsorted[start + col];
                        using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox, GUILayout.Width(cellW + 8f)))
                        {
                            var r = GUILayoutUtility.GetRect(cellW, cellW, GUILayout.Width(cellW), GUILayout.Height(cellW));
                            EditorGUI.DrawRect(r, new Color(0, 0, 0, 0.25f));
                            var tex = FeatureArtHub.Thumb(img.file);
                            if (tex != null) GUI.DrawTexture(r, tex, ScaleMode.ScaleToFit);
                            if (Event.current.type == EventType.MouseDown && r.Contains(Event.current.mousePosition))
                            {
                                Event.current.Use();
                                ShowImageMenu(node, man, img, "unsorted");
                            }
                            GUILayout.Label(new GUIContent(img.DisplayName, img.DisplayName), EditorStyles.centeredGreyMiniLabel, GUILayout.Width(cellW));
                            using (new EditorGUILayout.HorizontalScope(GUILayout.Width(cellW)))
                            {
                                if (GUILayout.Button("操作 / 指派", EditorStyles.miniButton))
                                    ShowImageMenu(node, man, img, "unsorted");
                            }
                        }
                    }
                    GUILayout.FlexibleSpace();
                }
            }
        }

        // ───────────── 4. 模型版本与 3D 管线状态 ─────────────
        static void DrawModelsAndPipeline(FeatureArtNode node, FeatureArtSlot slot, HubManifest man)
        {
            if (man.models.Count == 0 && man.images.Count == 0 && (man.partSlots == null || man.partSlots.Count == 0))
            {
                EditorGUILayout.HelpBox("素材中心里还没有这个对象的素材。可直接拖本地图到上方格子，或点「复制 Flow 拆图词」出图后拖入。", MessageType.None);
            }

            foreach (var m in man.models.OrderBy(m => m.ver))
            {
                using (new EditorGUILayout.HorizontalScope(GUILayout.Width(FeatureArtGui.Width)))
                {
                    EditorGUILayout.LabelField($"模型 v{m.ver:000}  {m.stage}{(m.adopted ? "  ✓采用" : "")}  {m.orig}", EditorStyles.miniLabel);
                    if (!m.adopted && GUILayout.Button("设为采用", EditorStyles.miniButton, GUILayout.Width(64)))
                    {
                        if (!FeatureArtHub.AdoptModel(node.id, m.id, out var err))
                            EditorUtility.DisplayDialog("采用模型失败", err, "好");
                        GUIUtility.ExitGUI();
                    }
                    if (GUILayout.Button("定位", EditorStyles.miniButton, GUILayout.Width(42)))
                        EditorUtility.RevealInFinder(FeatureArtHub.Root + "/" + m.file);
                }
            }

            if (slot != null && slot.bindKind == "InstancedMesh" && man.models.Any(m => m.adopted))
            {
                var bound = !string.IsNullOrEmpty(slot.location);
                if (GUILayout.Button(bound ? "用采用的模型重新导入并绑定（会覆盖母带）" : "导入采用的模型并绑定"))
                    FeatureArtHub.ImportAdopted(node, slot);
            }

            var pipe = FeatureArtHub.PipelineInfo(node.id);
            if (pipe != null)
            {
                using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox, GUILayout.Width(FeatureArtGui.Width)))
                {
                    var qaText = pipe.HasQa ? (pipe.QaPassed ? "QA通过" : $"QA未过({pipe.QaErrors}项)") : "未跑QA";
                    GUILayout.Label($"3D 管线状态：通过 {pipe.Passed}/{pipe.TotalStages}" +
                        (pipe.Warn > 0 ? $" · 警告 {pipe.Warn}" : "") +
                        (pipe.Failed > 0 ? $" · 失败 {pipe.Failed}" : "") +
                        $" · {qaText}", EditorStyles.miniLabel);
                    if (GUILayout.Button("网页看管线", EditorStyles.miniButton, GUILayout.Width(76)))
                        FeatureArtHub.OpenWeb(node.id);
                }
            }
        }

        // ───────────── 菜单与拖放工具 ─────────────
        static void ShowImageMenu(FeatureArtNode node, HubManifest man, HubImage img, string currentSlot)
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("重命名图片…"), false, () =>
            {
                FeatureArtInputDialog.Show("重命名图片", $"原名：{img.orig}", img.Stem, newName =>
                {
                    if (!FeatureArtHub.RenameImage(node.id, img.id, newName, out var err))
                        EditorUtility.DisplayDialog("重命名图片失败", err, "好");
                });
            });
            menu.AddSeparator("");
            foreach (var (key, label) in MainViewSlots.Concat(ExtraViewSlots))
            {
                var (role, view) = FeatureArtHub.SlotToRoleView(key);
                var same = currentSlot == key;
                menu.AddItem(new GUIContent("改为/" + label), same, () =>
                {
                    if (!same && !FeatureArtHub.AssignImage(node.id, img.id, role, view, out var err))
                        EditorUtility.DisplayDialog("改派失败", err, "好");
                });
            }
            if (man.partSlots != null && man.partSlots.Count > 0)
            {
                foreach (var ps in man.partSlots)
                {
                    var target = "part:" + ps.id;
                    var same = currentSlot == target;
                    menu.AddItem(new GUIContent("改为/零件拆分/" + ps.name), same, () =>
                    {
                        if (!same && !FeatureArtHub.AssignImage(node.id, img.id, "part", ps.id, out var err))
                            EditorUtility.DisplayDialog("改派失败", err, "好");
                    });
                }
            }
            menu.AddItem(new GUIContent("改为/待分配视角"), currentSlot == "unsorted", () =>
            {
                if (currentSlot != "unsorted" && !FeatureArtHub.AssignImage(node.id, img.id, "unsorted", "", out var err))
                    EditorUtility.DisplayDialog("改派失败", err, "好");
            });

            if (currentSlot != "unsorted")
            {
                menu.AddItem(new GUIContent("从本地上传新图到此格…"), false, () => PickLocalAndUpload(node.id, currentSlot));
            }
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("在文件夹中显示"), false, () =>
                EditorUtility.RevealInFinder(FeatureArtHub.Root + "/" + img.file));
            menu.AddItem(new GUIContent("删除图片（移入 _trash）"), false, () =>
            {
                if (EditorUtility.DisplayDialog("删除图片", $"确定删除「{img.DisplayName}」？（文件将移入 _trash）", "删除", "取消"))
                {
                    if (!FeatureArtHub.DeleteImage(node.id, img.id, out var err))
                        EditorUtility.DisplayDialog("删除图片失败", err, "好");
                }
            });
            menu.ShowAsContext();
        }

        static void PickLocalAndUpload(string nodeId, string slotKey)
        {
            var path = EditorUtility.OpenFilePanel("选择图片入库到素材中心", "", "png,jpg,jpeg,webp,bmp,gif");
            if (string.IsNullOrEmpty(path)) return;
            if (!FeatureArtHub.UploadImageFile(nodeId, path, slotKey, out var err))
                EditorUtility.DisplayDialog("上传图片", err, "好");
        }

        static void HandleDropOnRect(Rect rect, Action<List<string>> onImageFiles)
        {
            var evt = Event.current;
            if (evt.type != EventType.DragUpdated && evt.type != EventType.DragPerform) return;
            if (!rect.Contains(evt.mousePosition)) return;

            var imgs = CollectDraggedImagePaths();
            if (imgs.Count == 0) return;

            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (evt.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                evt.Use();
                onImageFiles(imgs);
                GUIUtility.ExitGUI();
            }
            else
            {
                EditorGUI.DrawRect(rect, new Color(0.25f, 0.65f, 1f, 0.25f));
                evt.Use();
            }
        }

        static List<string> CollectDraggedImagePaths()
        {
            var outList = new List<string>();
            if (DragAndDrop.paths != null)
            {
                foreach (var p in DragAndDrop.paths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    var abs = Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(Application.dataPath, "..", p));
                    if (File.Exists(abs) && FeatureArtHub.IsImageFile(abs)) outList.Add(abs);
                }
            }
            if (outList.Count == 0 && DragAndDrop.objectReferences != null)
            {
                foreach (var obj in DragAndDrop.objectReferences)
                {
                    var assetPath = AssetDatabase.GetAssetPath(obj);
                    if (string.IsNullOrEmpty(assetPath)) continue;
                    var abs = Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));
                    if (File.Exists(abs) && FeatureArtHub.IsImageFile(abs)) outList.Add(abs);
                }
            }
            return outList.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        static void DrawDashedBorder(Rect r, Color c)
        {
            EditorGUI.DrawRect(new Rect(r.x, r.y, r.width, 1f), c);
            EditorGUI.DrawRect(new Rect(r.x, r.yMax - 1f, r.width, 1f), c);
            EditorGUI.DrawRect(new Rect(r.x, r.y, 1f, r.height), c);
            EditorGUI.DrawRect(new Rect(r.xMax - 1f, r.y, 1f, r.height), c);
        }

        static void Copy(string id, bool branch) => Copy(id, branch ? "branch" : "self");

        static void Copy(string id, string scope)
        {
            var text = FeatureArtHub.FetchPrompt(id, scope);
            if (text == null) { EditorUtility.DisplayDialog("复制提示词", "素材中心服务没有启动或版本偏旧。先启动/升级服务后再试。", "好"); return; }
            EditorGUIUtility.systemCopyBuffer = text;
            Debug.Log("[素材中心] 提示词已复制（" + text.Length + " 字）。");
        }
    }
}
