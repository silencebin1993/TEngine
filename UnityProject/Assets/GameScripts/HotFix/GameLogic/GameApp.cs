using System.Collections.Generic;
using System.Reflection;
using GameLogic;
#if ENABLE_OBFUZ
using Obfuz;
#endif
using TEngine;
using UnityEngine;
#pragma warning disable CS0436


/// <summary>
/// 游戏App。
/// </summary>
#if ENABLE_OBFUZ
[ObfuzIgnore(ObfuzScope.TypeName | ObfuzScope.MethodName)]
#endif
public partial class GameApp
{
    private static List<Assembly> _hotfixAssembly;

    /// <summary>
    /// 热更域App主入口。
    /// </summary>
    /// <param name="objects"></param>
    public static void Entrance(object[] objects)
    {
        GameEventHelper.Init();
        _hotfixAssembly = (List<Assembly>)objects[0];
        Log.Warning("======= 看到此条日志代表你成功运行了热更新代码 =======");
        Log.Warning("======= Entrance GameApp =======");
        Utility.Unity.AddDestroyListener(Release);
        Log.Warning("======= StartGameLogic =======");
        StartGameLogic();
    }

    private static void StartGameLogic()
    {
        // FG15-SYS-03（FGR-SYS-060 / 062）：最先装崩溃记录与日志轮换，后面任何一步出错都有记录。
        GameLogic.Diagnostics.CrashReporter.Install();
        // FG-GAP-012：配置表损坏 / 缺失时不带着坏表进主菜单，只弹“文件损坏，请校验完整性”（可安全退出）。
        string configError = GameLogic.Diagnostics.ConfigIntegrity.Probe();
        if (configError != null)
        {
            GameLogic.Diagnostics.ConfigIntegrity.ShowCorruptScreen(configError);
            return;
        }

        // 正式游戏框架启动。注册所有阶段与更新驱动。
        // 详见 DesignDocs/Game_Framework_Design.md §8。
        GameLogic.Stage.GameRoot.Startup();

        // 开发与发行标准都是最低 120 帧：冷启动就关垂直同步并应用目标帧率（默认 120），不等进入玩法后的设置面板。
        GameLogic.Settings.FramePacing.ApplyStored();
        // FG15-UX-01：画质子项（阴影 / 后处理接收口）与玩家确认过的分辨率、窗口模式在冷启动时套用。
        GameLogic.Settings.GameSettings.ApplyQuality();
        GameLogic.Settings.DisplayModeService.ApplyStored();

        // 正式界面默认不叠放开发 FPS 窗口，避免遮住资源 HUD。
        if (Debugger.Instance != null) Debugger.Instance.enabled = false;

        FixUiRootReferenceResolution();

        // ER2-BOOT-01：冷启动第一屏必须是《地球归还》正式主菜单（新建/继续/读取/设置/退出）；
        // 旧细胞原型期 12 套 UI 面板已随 FG-GAP-268 彻底拆除。
        GameModule.UI.ShowUIAsync<GameLogic.MainMenuUI>();
    }

    /// <summary>共享 <c>UIRoot</c>（<c>Assets/TEngine/</c> 框架资产，禁止直接改）上的 CanvasScaler
    /// 遗留手机竖屏参考分辨率 750x1334，与本项目实际目标 1920x1080 横屏不符——UI Toolkit 侧
    /// <c>BattleHudPanelSettings</c> 已是 1920x1080，本项目不是竖屏手游。嵌套 Canvas（每个 UIWindow
    /// 自己的 Canvas）上的 CanvasScaler 在 Unity 里不参与实际缩放计算，只有这个共享根 Canvas 的
    /// CanvasScaler 才真正生效，所以必须在这里统一纠正一次，不能指望各窗口各自在运行时打补丁
    /// （旧写法曾经这样做，副作用是给嵌套 Canvas 设置 renderMode 会转发改写这个共享根 Canvas）。</summary>
    private static void FixUiRootReferenceResolution()
    {
        // 直接找场景里的 UIRoot（跟 UIModule.OnInit 用同一种查法），不依赖 UIModule 单例是否已经
        // OnInit 过——这里跑在 StartGameLogic 最早期，第一次真正触发 GameModule.UI 还在后面一行，
        // 此时读 UIModule.UIRoot 静态属性只会拿到 null（曾经这样写过，静默跳过、完全没生效）。
        GameObject uiRootGo = GameObject.Find("UIRoot");
        UnityEngine.UI.CanvasScaler scaler = uiRootGo != null
            ? uiRootGo.GetComponentInChildren<UnityEngine.UI.CanvasScaler>()
            : null;
        if (scaler == null)
        {
            Log.Warning("[GameApp] UIRoot 未找到 CanvasScaler，跳过参考分辨率纠正。");
            return;
        }

        scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = UnityEngine.UI.CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;
    }

    private static void Release()
    {
        SingletonSystem.Release();
        Log.Warning("======= Release GameApp =======");
    }
}
