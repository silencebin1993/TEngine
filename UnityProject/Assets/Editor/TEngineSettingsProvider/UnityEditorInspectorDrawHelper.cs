#if UNITY_EDITOR
using UnityEngine;
using UnityEngine.UIElements;
using UnityEditor;
using System.Collections.Generic;
using GameLogic;
using TEngine.Editor.UI;
using UnityEngine.Events;

[InitializeOnLoad]
public static class UnityEditorInspectorDrawHelper
{
    private const double PollIntervalSec = 0.5;
    private const int MaxCreateRetries = 5;

    private static readonly Dictionary<EditorWindow, VisualElement> m_bindButtonsByWindow = new();
    private static readonly List<EditorWindow> m_windowsToRemove = new();
    private static double m_nextCheckTime;
    private static bool m_dirty = true;
    public static UnityAction<EditorWindow> OnCreateButton;
    public static UnityAction<EditorWindow> OnDestroyButton;

    static UnityEditorInspectorDrawHelper()
    {
        Selection.selectionChanged -= OnSelectionChanged;
        Selection.selectionChanged += OnSelectionChanged;
        EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        EditorApplication.update -= UpdateBindButtons;
        EditorApplication.update += UpdateBindButtons;
    }

    static void OnSelectionChanged()
    {
        m_dirty = true;
    }

    static void OnPlayModeStateChanged(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.EnteredEditMode)
        {
            m_dirty = true;
        }
    }

    static void UpdateBindButtons()
    {
        // PlayMode 下无需每帧扫描 Inspector 窗口，直接跳过。
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            return;
        }

        double now = EditorApplication.timeSinceStartup;
        if (!m_dirty && now < m_nextCheckTime)
        {
            return;
        }
        m_dirty = false;
        m_nextCheckTime = now + PollIntervalSec;

        bool shouldShowButton = ShouldShowBindButton();

        // 仅在需要展示按钮或已有已挂按钮时才扫描全部 Inspector 窗口。
        if (shouldShowButton || m_bindButtonsByWindow.Count > 0)
        {
            var allWindows = Resources.FindObjectsOfTypeAll<EditorWindow>();
            for (int i = 0; i < allWindows.Length; i++)
            {
                var window = allWindows[i];
                if (window != null && window.GetType().Name == "InspectorWindow" && window.rootVisualElement != null)
                {
                    UpdateButtonForWindow(window, shouldShowButton);
                }
            }
        }

        // 清理不存在的窗口引用
        if (m_bindButtonsByWindow.Count > 0)
        {
            m_windowsToRemove.Clear();
            foreach (var kvp in m_bindButtonsByWindow)
            {
                if (kvp.Key == null)
                {
                    m_windowsToRemove.Add(kvp.Key);
                }
            }
            for (int i = 0; i < m_windowsToRemove.Count; i++)
            {
                m_bindButtonsByWindow.Remove(m_windowsToRemove[i]);
            }
            m_windowsToRemove.Clear();
        }
    }

    static void UpdateButtonForWindow(EditorWindow window, bool shouldShowButton)
    {
        if (window == null || window.rootVisualElement == null) return;

        var hasButton = m_bindButtonsByWindow.ContainsKey(window);

        if (shouldShowButton && !hasButton)
        {
            CreateButton(window, 0);
            OnCreateButton?.Invoke(window);
        }
        else if (!shouldShowButton && hasButton)
        {
            DestroyButton(window);
            OnDestroyButton?.Invoke(window);
        }
    }

    static bool ShouldShowBindButton()
    {
        var selectedGameObjects = Selection.gameObjects;
        if (selectedGameObjects == null || selectedGameObjects.Length == 0)
        {
            return false;
        }
        if (!ScriptGeneratorSetting.Instance.UseBindComponent)
        {
            return false;
        }
        for (int i = 0; i < selectedGameObjects.Length; i++)
        {
            var go = selectedGameObjects[i];
            if (go == null || !go.TryGetComponent<RectTransform>(out _) || go.TryGetComponent<UIBindComponent>(out _))
            {
                return false;
            }
        }
        return true;
    }

    static void CreateButton(EditorWindow window, int retry)
    {
        if (window == null || window.rootVisualElement == null) return;

        // 查找Add Component按钮
        var addComponentButton = window.rootVisualElement.Q(className: "unity-inspector-add-component-button");
        if (addComponentButton == null)
        {
            if (retry < MaxCreateRetries && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                // 延迟一帧再尝试，确保UI已经构建完成
                int nextRetry = retry + 1;
                EditorApplication.delayCall += () => CreateButton(window, nextRetry);
            }
            return;
        }

        // 检查是否已经存在我们的按钮
        if (window.rootVisualElement.Q("bind-ui-component-button-holder") != null)
            return;

        // 创建按钮容器
        var buttonHolder = new VisualElement();
        buttonHolder.name = "bind-ui-component-button-holder";
        buttonHolder.style.flexDirection = FlexDirection.Row;
        buttonHolder.style.justifyContent = Justify.Center;
        buttonHolder.style.marginTop = 5f;
        buttonHolder.style.marginBottom = 5f;

        // 创建按钮
        var button = new Button(OnBindButtonClicked);
        button.name = "bind-ui-component-button";
        button.text = "Bind UI Component";
        button.style.height = 24f;
        button.style.unityTextAlign = TextAnchor.MiddleCenter;

        button.style.width = 230f;
        button.style.height = 25f;
        button.style.marginLeft = 2f;
        button.style.marginRight = 2f;
        button.style.marginTop = -3f;
        button.style.marginBottom = 15f;

        buttonHolder.Add(button);

        // 找到Add Component按钮的父容器，并在其后插入我们的按钮
        var addComponentParent = addComponentButton.parent;
        if (addComponentParent != null)
        {
            // 找到Add Component按钮在父容器中的索引
            int addComponentIndex = addComponentParent.IndexOf(addComponentButton);

            // 在Add Component按钮后面插入我们的按钮
            if (addComponentIndex >= 0)
            {
                addComponentParent.Insert(addComponentIndex + 1, buttonHolder);
            }
            else
            {
                addComponentParent.Add(buttonHolder);
            }

            m_bindButtonsByWindow[window] = buttonHolder;
        }
    }

    static void DestroyButton(EditorWindow window)
    {
        if (m_bindButtonsByWindow.TryGetValue(window, out var buttonHolder))
        {
            buttonHolder.RemoveFromHierarchy();
            m_bindButtonsByWindow.Remove(window);
        }
    }

    static void OnBindButtonClicked()
    {
        var selectedGameObjects = Selection.gameObjects;
        if (selectedGameObjects.Length <= 0) return;

        for (int i = 0; i < selectedGameObjects.Length; i++)
        {
            var go = selectedGameObjects[i];
            if (go != null && !go.TryGetComponent<UIBindComponent>(out _))
            {
                ScriptGenerator.GenerateUIComponentScript();
                ScriptGenerator.GenerateCSharpScript(false);
                Debug.Log($"{go.name}: Bind UI Component");
            }
        }
    }
}
#endif