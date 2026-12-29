using System;
using Cysharp.Threading.Tasks;
using TEngine;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.Kit
{
    /// <summary>
    /// FG0-UX-01：UI 基础件面板的公共宿主。每个面板一个 GameObject、一个 UIDocument（UI Toolkit 红线 3），
    /// 共用静态缓存的 <c>BattleHudPanelSettings</c>（全宿主共享一次加载、按引用计数统一释放），按 <c>UI_WORKFLOW_GUIDE.md</c> 分层表的 sortingOrder 摆放；
    /// 低频弹窗可通过 <see cref="LazyLoad"/> 延后到首次打开时再经 <see cref="EnsureLoaded"/> 加载 UXML 并挂 UIDocument，避免冷启动一次性挂载几十份闲置视觉树。
    /// 子类只做绑定（<see cref="OnReady"/>）。
    /// </summary>
    public abstract class UiKitPanelHost : MonoBehaviour
    {
        private const string SharedPanelSettingsLocation = "BattleHudPanelSettings";

        private static PanelSettings s_sharedPanelSettings;
        private static int s_sharedPanelRefCount;
        private static bool s_sharedPanelLoading;
        private static UniTaskCompletionSource<PanelSettings> s_sharedPanelWaiter;

        private UIDocument _document;
        private VisualTreeAsset _visualTree;
        private bool _usesSharedPanelSettings;
        private bool _loading;
        private IPanel _registeredPanel;
        private object _pendingChildParent;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetSharedPanelCache()
        {
            s_sharedPanelSettings = null;
            s_sharedPanelRefCount = 0;
            s_sharedPanelLoading = false;
            s_sharedPanelWaiter = null;
        }

        protected abstract string UxmlLocation { get; }
        protected abstract int SortingOrder { get; }

        /// <summary>是否为按需懒加载面板：true 时 <c>Start()</c> 不加载 UXML / 不挂 <see cref="UIDocument"/>，首次打开时由 <see cref="EnsureLoaded"/> 触发加载。</summary>
        protected virtual bool LazyLoad => false;

        public VisualElement Root { get; private set; }
        public bool IsReady => Root != null;
        public bool IsLoading => _loading;

        /// <summary>本面板的分层（sortingOrder）。</summary>
        public int Layer => SortingOrder;

        /// <summary>
        /// 有没有层级高于 <paramref name="order"/> 的 UI 基础件面板正以模态开着（例如图鉴 30075、统计 30076、反应记录 30077、按键 30080）。
        /// 全局开关键（固件库键、图鉴键）据此判断：上面盖着更高层的面板时不在它下面开 / 关一个看不见的模态（否则 Esc 先关掉的是看不见的那个）。
        /// 只在按键当下调用，O(模态数)。
        /// </summary>
        public static bool AnyModalAbove(int order)
        {
            foreach (object owner in GameLogic.Core.InputRouter.ModalOwnerList)
            {
                if (owner is UiKitPanelHost host && host != null && !UiEscapeStack.IsPageSuspended(host) && host.Layer > order)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>以 <paramref name="parent"/> 的子页方式打开可能尚未懒加载的 <paramref name="child"/>：同步就绪与异步就绪两条路径都能保持父子 Esc 栈关系。</summary>
        public static void OpenChildPanel(object parent, UiKitPanelHost child, Action open)
        {
            if (child != null && !child.IsReady)
            {
                child._pendingChildParent = parent;
            }
            UiEscapeStack.OpenChild(parent, open);
        }

        public void ClearPendingChildParent() => _pendingChildParent = null;

        public UIDocument Document => _document;

        private void Start()
        {
            if (!LazyLoad)
            {
                LoadAsync().Forget();
            }
        }

        /// <summary>确保面板 UXML 与 <see cref="UIDocument"/> 已挂载。优先尝试同步加载让首次打开当帧就绪，无法同步时自动回退异步加载。</summary>
        public bool EnsureLoaded()
        {
            if (IsReady)
            {
                return true;
            }
            if (!Application.isPlaying)
            {
                return false;
            }
            if (_loading)
            {
                return false;
            }
            if (TryLoadSync())
            {
                return true;
            }
            if (!_loading && !IsReady)
            {
                LoadAsync().Forget();
            }
            return IsReady;
        }

        /// <summary>异步确保面板已挂载就绪（供全量自检 / 预热调用）。</summary>
        public async UniTask EnsureLoadedAsync()
        {
            if (IsReady || !Application.isPlaying)
            {
                return;
            }
            if (!_loading)
            {
                await LoadAsync();
                return;
            }
            while (_loading && !IsReady && this != null)
            {
                await UniTask.Yield();
            }
        }

        private bool TryLoadSync()
        {
            if (this == null || !gameObject.activeInHierarchy || GameModule.Resource == null)
            {
                return false;
            }

            PanelSettings panelSettings = AcquireSharedPanelSettingsSync();
            if (panelSettings == null)
            {
                return false;
            }

            VisualTreeAsset visualTree = null;
            try
            {
                visualTree = GameModule.Resource.LoadAsset<VisualTreeAsset>(UxmlLocation);
            }
            catch (Exception)
            {
                return false;
            }

            if (visualTree == null)
            {
                return false;
            }

            _visualTree = visualTree;
            AttachDocument(panelSettings);
            if (_document.rootVisualElement != null)
            {
                FinishSetup();
                return true;
            }

            WaitForRootAndFinishAsync().Forget();
            return false;
        }

        private async UniTask LoadAsync()
        {
            if (IsReady || _loading || this == null)
            {
                return;
            }
            _loading = true;
            try
            {
                _visualTree = await GameModule.Resource.LoadAssetAsync<VisualTreeAsset>(UxmlLocation);
                PanelSettings panelSettings = await AcquireSharedPanelSettingsAsync();
                if (this == null)
                {
                    if (_visualTree != null)
                    {
                        GameModule.Resource.UnloadAsset(_visualTree);
                        _visualTree = null;
                    }
                    return;
                }
                if (_visualTree == null || panelSettings == null)
                {
                    Log.Error($"[{GetType().Name}] 加载 {UxmlLocation} / {SharedPanelSettingsLocation} 失败，面板不可用。");
                    return;
                }
                AttachDocument(panelSettings);
                for (int guard = 0; guard < 10 && _document.rootVisualElement == null; guard++)
                {
                    await UniTask.Yield();
                }
                if (this == null || _document == null || _document.rootVisualElement == null)
                {
                    Log.Error($"[{GetType().Name}] rootVisualElement 等待超时。");
                    return;
                }
                FinishSetup();
            }
            finally
            {
                _loading = false;
            }
        }

        private async UniTaskVoid WaitForRootAndFinishAsync()
        {
            _loading = true;
            try
            {
                for (int guard = 0; guard < 10 && this != null && _document != null && _document.rootVisualElement == null; guard++)
                {
                    await UniTask.Yield();
                }
                if (this == null || _document == null || _document.rootVisualElement == null)
                {
                    Log.Error($"[{GetType().Name}] rootVisualElement 等待超时。");
                    return;
                }
                FinishSetup();
            }
            finally
            {
                _loading = false;
            }
        }

        private void AttachDocument(PanelSettings panelSettings)
        {
            if (!_usesSharedPanelSettings)
            {
                _usesSharedPanelSettings = true;
                s_sharedPanelRefCount++;
            }
            _document = gameObject.AddComponent<UIDocument>();
            _document.panelSettings = panelSettings;
            _document.visualTreeAsset = _visualTree;
            _document.sortingOrder = SortingOrder;
        }

        private void FinishSetup()
        {
            if (IsReady || _document == null || _document.rootVisualElement == null)
            {
                return;
            }
            Root = _document.rootVisualElement;
            Root.pickingMode = PickingMode.Ignore;
            _registeredPanel = Root.panel;
            Common.UiWindowFocus.RegisterPanel(_registeredPanel);
            UiTextFocusProbe.Register(Root);
            UiEscapeStack.RegisterPage(this, Root);
            object childParent = _pendingChildParent;
            _pendingChildParent = null;
            if (childParent != null)
            {
                UiEscapeStack.OpenChild(childParent, () => OnReady(Root));
            }
            else
            {
                OnReady(Root);
            }
            UiPanelHelp.Attach(UxmlLocation, Root, SortingOrder); // FG15-UX-04（FGR-UX-042）：标题栏右上角统一的“?”
        }

        private static PanelSettings AcquireSharedPanelSettingsSync()
        {
            if (s_sharedPanelSettings != null)
            {
                return s_sharedPanelSettings;
            }
            if (s_sharedPanelLoading)
            {
                return null;
            }
            try
            {
                PanelSettings loaded = GameModule.Resource.LoadAsset<PanelSettings>(SharedPanelSettingsLocation);
                if (loaded != null)
                {
                    s_sharedPanelSettings = loaded;
                }
                return s_sharedPanelSettings;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async UniTask<PanelSettings> AcquireSharedPanelSettingsAsync()
        {
            if (s_sharedPanelSettings != null)
            {
                return s_sharedPanelSettings;
            }
            if (s_sharedPanelLoading && s_sharedPanelWaiter != null)
            {
                return await s_sharedPanelWaiter.Task;
            }
            s_sharedPanelLoading = true;
            var waiter = new UniTaskCompletionSource<PanelSettings>();
            s_sharedPanelWaiter = waiter;
            try
            {
                PanelSettings loaded = await GameModule.Resource.LoadAssetAsync<PanelSettings>(SharedPanelSettingsLocation);
                if (s_sharedPanelSettings == null)
                {
                    s_sharedPanelSettings = loaded;
                }
                else if (loaded != null)
                {
                    GameModule.Resource.UnloadAsset(loaded);
                }
                waiter.TrySetResult(s_sharedPanelSettings);
                return s_sharedPanelSettings;
            }
            catch (Exception)
            {
                waiter.TrySetResult(null);
                return null;
            }
            finally
            {
                s_sharedPanelLoading = false;
                s_sharedPanelWaiter = null;
            }
        }

        /// <summary>UXML 已实例化。子类在这里 Q 节点、注册事件。</summary>
        protected abstract void OnReady(VisualElement root);

        protected virtual void OnDestroy()
        {
            _pendingChildParent = null;
            UiEscapeStack.UnregisterPage(this);
            if (_registeredPanel != null)
            {
                Common.UiWindowFocus.UnregisterPanel(_registeredPanel);
                _registeredPanel = null;
            }
            if (_visualTree != null)
            {
                GameModule.Resource.UnloadAsset(_visualTree);
                _visualTree = null;
            }
            if (_usesSharedPanelSettings)
            {
                _usesSharedPanelSettings = false;
                if (s_sharedPanelRefCount > 0)
                {
                    s_sharedPanelRefCount--;
                }
                if (s_sharedPanelRefCount == 0 && s_sharedPanelSettings != null)
                {
                    GameModule.Resource.UnloadAsset(s_sharedPanelSettings);
                    s_sharedPanelSettings = null;
                }
            }
            UiTextFocusProbe.Unregister(Root);
            Root = null;
        }
    }
}
