#if !UNITY_6000_3_OR_NEWER

#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;
using UnityEngine.SceneManagement;
using UnityEditor.SceneManagement;

namespace TEngine
{
    /// <summary>
    /// SceneSwitcher
    /// </summary>
    public partial class UnityToolbarExtenderRight
    {
        private static List<(string sceneName, string scenePath)> m_InitScenes;
        private static List<(string sceneName, string scenePath)> m_DefaultScenes;
        private static List<(string sceneName, string scenePath)> m_OtherScenes;

        private static string initScenePath = "Assets/Scenes";
        // 内容仓迁移后场景目录为 GameRes/Raw/Scenes；旧的 AssetRaw 已删除（见 CLAUDE.md 路径约束）。
        private static string defaultScenePath = "Assets/GameRes/Raw/Scenes";
        
        static void UpdateScenes()
        {
            // 获取初始化场景和默认场景
            m_InitScenes = SceneSwitcher.GetScenesInPath(initScenePath);
            m_DefaultScenes = SceneSwitcher.GetScenesInPath(defaultScenePath);

            // 获取所有场景路径
            List<(string sceneName, string scenePath)> allScenes = SceneSwitcher.GetAllScenes();

            // 排除初始化场景和默认场景，获得其他场景
            m_OtherScenes = new List<(string sceneName, string scenePath)>(allScenes);
            m_OtherScenes.RemoveAll(scene =>
                m_InitScenes.Exists(init => init.scenePath == scene.scenePath) ||
                m_DefaultScenes.Exists(defaultScene => defaultScene.scenePath == scene.scenePath)
            );
        }

        static void OnToolbarGUI_SceneSwitch()
        {
            // 如果没有场景，直接返回
            if (m_InitScenes.Count == 0 && m_DefaultScenes.Count == 0 && m_OtherScenes.Count == 0)
                return;

            // 获取当前场景名称
            string currentSceneName = SceneManager.GetActiveScene().name;
            EditorGUILayout.LabelField("当前场景:", GUILayout.Width(52));

            // 使用 GUI.skin.button.CalcSize 计算文本的精确宽度
            GUIContent content = new GUIContent(currentSceneName);
            Vector2 textSize = GUI.skin.button.CalcSize(content);

            // 设置按钮宽度为文本的宽度，并限制最大值
            float buttonWidth = textSize.x;
            
            // 创建弹出菜单：main 保持顶层原样，同模块多场景收进子菜单，组间用分隔线隔开
            var menu = new GenericMenu();
            string activeScenePath = Application.isPlaying
                ? SceneManager.GetActiveScene().path
                : EditorSceneManager.GetActiveScene().path;
            bool hasAny = false;
            hasAny = AddScenesToMenu(m_InitScenes, menu, activeScenePath, hasAny, allowGrouping: false);
            hasAny = AddScenesToMenu(m_DefaultScenes, menu, activeScenePath, hasAny, allowGrouping: true);
            AddScenesToMenu(m_OtherScenes, menu, activeScenePath, hasAny, allowGrouping: true);

            // 自定义GUIStyle
            GUIStyle buttonStyle = new GUIStyle(GUI.skin.button)
            {
                alignment = TextAnchor.MiddleLeft // 左对齐
            };

            // 在工具栏中显示菜单
            if (GUILayout.Button(currentSceneName, buttonStyle, GUILayout.Width(buttonWidth)))
            {
                menu.ShowAsContext();
            }
        }

        private static bool AddScenesToMenu(List<(string sceneName, string scenePath)> scenes, GenericMenu menu, string activeScenePath, bool needSeparator, bool allowGrouping)
        {
            if (scenes == null || scenes.Count == 0)
            {
                return needSeparator;
            }
            if (needSeparator)
            {
                menu.AddSeparator(string.Empty);
            }
            foreach (var scene in scenes)
            {
                bool isActive = string.Equals(scene.scenePath, activeScenePath, System.StringComparison.OrdinalIgnoreCase);
                string label = allowGrouping ? SceneSwitcher.GetMenuLabel(scene.sceneName, scene.scenePath) : scene.sceneName;
                menu.AddItem(new GUIContent(label), isActive, () => SwitchScene(scene.scenePath));
            }
            return true;
        }

        static void SwitchScene(string scenePath)
        {
            // 保证场景是否保存
            if (SceneSwitcher.PromptSaveCurrentScene())
            {
                // 保存场景后切换到新场景
                EditorSceneManager.OpenScene(scenePath);
            }
        }
    }

    static class SceneSwitcher
    {
        // 仅供程序与自动化自检使用的内部场景，不在顶部场景切换下拉菜单中展示
        private static readonly HashSet<string> s_hiddenScenePaths = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
        {
            "Assets/PresentationLab/Scenes/PresentationLab.unity",
            "Assets/Scenes/FirstPlayableDemo.unity",
        };

        // 同模块场景二级菜单分组表（key 为场景路径，value 为菜单文件夹名）。
        // 约定：main 保持顶层原样；单场景模块暂留顶层；一旦同一模块出现多个场景，统一加入此处收进模块子菜单。
        private static readonly Dictionary<string, string> s_sceneMenuGroups = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
        {
            { "Assets/GameRes/Art/ThirdParty/DAVFX/Realistic 6D Lighting Explosions/URP/Demo Scene/Realistic 6D Explosions Demo Scene.unity", "特效" },
            { "Assets/GameRes/Art/ThirdParty/Piloto Studio/Super Realistic FX Bundle 02/Realistic Gunslinger/Realistic Gunslinger Demo.unity", "特效" },
            { "Assets/PresentationLab/Scenes/VfxBenchmarkShowcase.unity", "特效" },
        };

        public static string GetMenuLabel(string sceneName, string scenePath)
        {
            if (scenePath != null && s_sceneMenuGroups.TryGetValue(scenePath, out string groupName) && !string.IsNullOrEmpty(groupName))
            {
                return $"{groupName}/{sceneName}";
            }
            return sceneName;
        }

        public static bool PromptSaveCurrentScene()
        {
            // 检查当前场景是否有未保存的更改
            if (SceneManager.GetActiveScene().isDirty)
            {
                // 弹出保存对话框
                bool saveScene = EditorUtility.DisplayDialog(
                    "是否保存当前场景",
                    "当前场景有未保存的更改. 你是否想保存?",
                    "保存",
                    "取消"
                );

                // 如果选择保存，保存场景
                if (saveScene)
                {
                    EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
                }
                else
                {
                    // 如果选择取消，跳转到目标场景
                    return false; // 表示取消
                }

                return true;
            }

            return true; // 如果场景没有更改，直接返回 true
        }

        public static List<(string sceneName, string scenePath)> GetScenesInPath(string path)
        {
            var scenes = new List<(string sceneName, string scenePath)>();

            // 查找指定路径下的所有场景文件
            string[] guids = AssetDatabase.FindAssets("t:Scene", new[] { path });
            foreach (var guid in guids)
            {
                var scenePath = AssetDatabase.GUIDToAssetPath(guid);
                if (s_hiddenScenePaths.Contains(scenePath))
                {
                    continue;
                }
                var sceneName = Path.GetFileNameWithoutExtension(scenePath);
                scenes.Add((sceneName, scenePath));
            }

            return scenes;
        }

        // 获取项目中所有场景
        public static List<(string sceneName, string scenePath)> GetAllScenes()
        {
            var allScenes = new List<(string sceneName, string scenePath)>();

            // 查找项目中所有场景文件
            string[] guids = AssetDatabase.FindAssets("t:Scene");
            foreach (var guid in guids)
            {
                var scenePath = AssetDatabase.GUIDToAssetPath(guid);
                if (s_hiddenScenePaths.Contains(scenePath))
                {
                    continue;
                }
                var sceneName = Path.GetFileNameWithoutExtension(scenePath);
                allScenes.Add((sceneName, scenePath));
            }

            return allScenes;
        }
    }
}
#endif

#endif