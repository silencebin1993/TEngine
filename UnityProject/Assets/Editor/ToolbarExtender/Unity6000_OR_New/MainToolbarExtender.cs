#if UNITY_6000_3_OR_NEWER

using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.Toolbars;
using UnityEngine;
using UnityEngine.SceneManagement;

[InitializeOnLoad]
public class MainToolbarInitializeOnLoad
{
    static MainToolbarInitializeOnLoad()
    {
        MainToolbarSceneLauncherButton.Init();
        MainToolbarDropdownSceneSelector.Init();
        MainToolbarDropdownPlayMode.Init();
    }
}

public class MainToolbarSceneLauncherButton
{
    private const string PreviousSceneKey = "TEngine_PreviousScenePath"; // 用于存储之前场景路径的键
    private const string IsLauncherBtn = "TEngine_IsLauncher"; // 用于存储之前是否按下launcher

    private static readonly string SceneMain = "main";

    [MainToolbarElement("TEngine/Scene Launcher Button", defaultDockIndex = -10, defaultDockPosition = MainToolbarDockPosition.Middle)]
    private static MainToolbarElement ProjectSettingsButton()
    {
        var onIcon = EditorGUIUtility.IconContent("PlayButton").image as Texture2D;
        var offIcon = EditorGUIUtility.IconContent("StopButton").image as Texture2D;
        var icon = !EditorApplication.isPlaying ? onIcon : offIcon;
        var content = new MainToolbarContent("Launcher", icon, "");
        var launcherBtn = new MainToolbarButton(content, () => { SceneHelper.StartScene(SceneMain); })
        {
            displayed = true
        };
        return launcherBtn;
    }

    public static void Init()
    {
        EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        EditorApplication.quitting -= OnEditorQuit;
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        EditorApplication.quitting += OnEditorQuit;
    }

    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        ProjectSettingsButton();
        MainToolbar.Refresh("TEngine/Scene Launcher Button");
        if (state == PlayModeStateChange.EnteredEditMode)
        {
            // 从 EditorPrefs 读取之前的场景路径 并恢复之前的场景
            var previousScenePath = EditorPrefs.GetString(PreviousSceneKey, string.Empty);
            if (!string.IsNullOrEmpty(previousScenePath) && EditorPrefs.GetBool(IsLauncherBtn))
            {
                EditorApplication.delayCall += () =>
                {
                    if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                    {
                        EditorSceneManager.OpenScene(previousScenePath);
                    }
                };
            }

            EditorPrefs.SetBool(IsLauncherBtn, false);
        }
    }

    private static void OnEditorQuit()
    {
        EditorPrefs.SetString(PreviousSceneKey, "");
        EditorPrefs.SetBool(IsLauncherBtn, false);
    }

    private static class SceneHelper
    {
        private static string m_sceneToOpen;

        public static void StartScene(string sceneName)
        {
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPlaying = false;
            }

            var activeScene = SceneManager.GetActiveScene();

            // 缓存一下当前正在进行编辑的场景文件
            if (activeScene.isLoaded && activeScene.name != sceneName)
            {
                EditorPrefs.SetString(PreviousSceneKey, activeScene.path);
                EditorPrefs.SetBool(IsLauncherBtn, true);
            }

            m_sceneToOpen = sceneName;
            EditorApplication.update += OnUpdate;
        }

        private static void OnUpdate()
        {
            if (string.IsNullOrEmpty(m_sceneToOpen) ||
                EditorApplication.isPlaying || EditorApplication.isPaused ||
                EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                return;
            }

            EditorApplication.update -= OnUpdate;

            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                string[] guids = AssetDatabase.FindAssets("t:scene " + m_sceneToOpen, null);

                if (guids.Length <= 0)
                {
                    Debug.LogWarning("找不到场景文件");
                }
                else
                {
                    string scenePath = null;

                    for (int i = 0; i < guids.Length; i++)
                    {
                        scenePath = AssetDatabase.GUIDToAssetPath(guids[i]);

                        if (scenePath.EndsWith("/" + m_sceneToOpen + ".unity"))
                        {
                            break;
                        }
                    }

                    if (string.IsNullOrEmpty(scenePath))
                    {
                        scenePath = AssetDatabase.GUIDToAssetPath(guids[0]);
                    }

                    EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    EditorApplication.isPlaying = true;
                }
            }

            m_sceneToOpen = null;
        }
    }
}

public class MainToolbarDropdownSceneSelector
{
    const string kElementPath = "TEngine/Scene Switcher";

    private static List<(string sceneName, string scenePath)> m_initScenes;
    private static List<(string sceneName, string scenePath)> m_defaultScenes;
    private static List<(string sceneName, string scenePath)> m_otherScenes;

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

    private static string initScenePath = "Assets/Scenes";
    // 内容仓迁移后场景目录为 GameRes/Raw/Scenes；旧的 AssetRaw 已删除（见 CLAUDE.md 路径约束）。
    private static string defaultScenePath = "Assets/GameRes/Raw/Scenes";

    static string[] scenePaths;

    [MainToolbarElement(kElementPath, defaultDockPosition = MainToolbarDockPosition.Middle, defaultDockIndex = 50)]
    public static MainToolbarElement CreateSceneSelectorDropdown()
    {
        string activeSceneName;
        if (Application.isPlaying)
            activeSceneName = SceneManager.GetActiveScene().name;
        else
            activeSceneName = EditorSceneManager.GetActiveScene().name;
        if (activeSceneName.Length == 0)
            activeSceneName = "Untitled";

        var icon = EditorGUIUtility.IconContent("UnityLogo").image as Texture2D;
        var content = new MainToolbarContent(activeSceneName, icon, "Select active scene");
        return new MainToolbarDropdown(content, ShowDropdownMenu);
    }

    public static void Init()
    {
        EditorApplication.projectChanged += UpdateScenes;
        UpdateScenes();
        SceneManager.activeSceneChanged += SceneSwitched;
        EditorSceneManager.activeSceneChangedInEditMode += SceneSwitched;
    }

    static void ShowDropdownMenu(Rect dropDownRect)
    {
        BuildDropdownMenu().DropDown(dropDownRect);
    }

    private static GenericMenu BuildDropdownMenu()
    {
        var menu = new GenericMenu();
        string activeScenePath = Application.isPlaying
            ? SceneManager.GetActiveScene().path
            : EditorSceneManager.GetActiveScene().path;
        bool hasAny = false;
        hasAny = AddScenesToMenu(m_initScenes, menu, activeScenePath, hasAny, allowGrouping: false);
        hasAny = AddScenesToMenu(m_defaultScenes, menu, activeScenePath, hasAny, allowGrouping: true);
        AddScenesToMenu(m_otherScenes, menu, activeScenePath, hasAny, allowGrouping: true);
        return menu;
    }

    private static string GetMenuLabel(string sceneName, string scenePath)
    {
        if (scenePath != null && s_sceneMenuGroups.TryGetValue(scenePath, out string groupName) && !string.IsNullOrEmpty(groupName))
        {
            return $"{groupName}/{sceneName}";
        }
        return sceneName;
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
            string label = allowGrouping ? GetMenuLabel(scene.sceneName, scene.scenePath) : scene.sceneName;
            menu.AddItem(new GUIContent(label), isActive, () =>
            {
                SwitchScene(scene.scenePath);
            });
        }
        return true;
    }

    static void SwitchScene(string scenePath)
    {
        if (Application.isPlaying)
        {
            string sceneName = Path.GetFileNameWithoutExtension(scenePath);
            if (Application.CanStreamedLevelBeLoaded(sceneName))
            {
                Debug.Log($"Switching to scene: {sceneName}");
                SceneManager.LoadScene(sceneName);
            }
            else
            {
                Debug.LogError($"Scene '{sceneName}' is not in the Build Settings.");
            }
        }
        else
        {
            if (File.Exists(scenePath))
            {
                if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                {
                    Debug.Log($"Switching to scene: {scenePath}");
                    EditorSceneManager.OpenScene(scenePath);
                }
            }
            else
            {
                Debug.LogError($"Scene at path '{scenePath}' does not exist.");
            }
        }
    }

    static void SceneSwitched(Scene oldScene, Scene newScene)
    {
        MainToolbar.Refresh(kElementPath);
    }

    static void UpdateScenes()
    {
        m_initScenes = SceneSwitcher.GetScenesInPath(initScenePath);
        m_defaultScenes = SceneSwitcher.GetScenesInPath(defaultScenePath);

        List<(string sceneName, string scenePath)> allScenes = GetScenesInPath();
        m_otherScenes = new List<(string sceneName, string scenePath)>(allScenes);
        m_otherScenes.RemoveAll(scene =>
            m_initScenes.Exists(init => init.scenePath == scene.scenePath) ||
            m_defaultScenes.Exists(abScene => abScene.scenePath == scene.scenePath));
    }

    private static List<(string sceneName, string scenePath)> GetScenesInPath()
    {
        var allScenes = new List<(string sceneName, string scenePath)>();

        // 仅扫描业务项目的 Assets，排除 Packages 中插件携带的示例场景。
        string[] guids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets" });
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

    private static class SceneSwitcher
    {
        public static List<(string sceneName, string scenePath)> GetScenesInPath(string path)
        {
            var scenes = new List<(string sceneName, string scenePath)>();
            var guids = AssetDatabase.FindAssets("t:Scene", new string[] { path });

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

        public static bool PromptSaveCurrentScene()
        {
            if (SceneManager.GetActiveScene().isDirty)
            {
                bool saveScene = EditorUtility.DisplayDialog(
                    "是否保存当前场景",
                    "当前场景有未保存的更改，是否想保存？",
                    "保存",
                    "取消");

                if (saveScene)
                {
                    EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
                }
                else
                {
                    return false;
                }
                return true;
            }
            return true;
        }
    }
}

public class MainToolbarDropdownPlayMode
{
    const string kElementPath = "TEngine/Play Mode";

    private static readonly string[] _resourceModeNames =
    {
        "EditorMode (编辑器下的模拟模式)",
        "OfflinePlayMode (单机模式)",
        "HostPlayMode (联机运行模式)",
        "WebPlayMode (WebGL运行模式)"
    };

    private static int _resourceModeIndex = 0;
    public static int ResourceModeIndex => _resourceModeIndex;

    private static MainToolbarElement m_btn;

    [MainToolbarElement(kElementPath, defaultDockPosition = MainToolbarDockPosition.Middle, defaultDockIndex = 51)]
    public static MainToolbarElement CreateExampleDropdown()
    {
        var content = new MainToolbarContent(_resourceModeNames[ResourceModeIndex]);
        m_btn = new MainToolbarDropdown(content, ShowDropdownMenu)
        {
            enabled = !EditorApplication.isPlaying
        };
        _resourceModeIndex = EditorPrefs.GetInt("EditorPlayMode");
        return m_btn;
    }

    public static void Init()
    {
        // 监听播放模式变化
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        // EditorApplication.projectChanged += UpdateScenes;
        // SceneManager.activeSceneChanged += SceneSwitched;
        // EditorSceneManager.activeSceneChangedInEditMode += SceneSwitched;
    }
    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        CreateExampleDropdown();
        MainToolbar.Refresh(kElementPath);
    }

    static void ShowDropdownMenu(Rect dropDownRect)
    {
        var menu = new GenericMenu();

        for (var index = 0; index < _resourceModeNames.Length; index++)
        {
            int i = index;
            var resourceModeName = _resourceModeNames[index];
            menu.AddItem(new GUIContent(resourceModeName), false, () =>
            {
                _resourceModeIndex = i;
                Debug.Log($"更改编辑器资源运行模式：{_resourceModeNames[_resourceModeIndex]}");
                EditorPrefs.SetInt("EditorPlayMode", _resourceModeIndex);
                MainToolbar.Refresh(kElementPath);
            });
        }

        menu.DropDown(dropDownRect);
    }
}

#endif
