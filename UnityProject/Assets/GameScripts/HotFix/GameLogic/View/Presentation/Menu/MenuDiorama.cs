// PL-MENU-01 → production/design/presentation-track/handoff/PL-MENU-01.md
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-MENU-01 主菜单 3D 背景小景（[PL-MenuDiorama]，17:30 黄昏，0.6°/s 缓慢环绕，
    /// ReducedMotion 开启静止，关闭/进游戏完全销毁释放零泄漏，零 sim 污染）。
    /// </summary>
    public static class MenuDiorama
    {
        public const string RootName = "[PL-MenuDiorama]";
        public const float DuskHour = 17.5f;
        public const float OrbitDegPerSecond = 0.6f;

        private static GameObject _root;
        private static float _orbitAngleDeg;

        public static bool IsActive => _root != null;
        public static float OrbitAngleDeg => _orbitAngleDeg;
        public static int ActiveCount => _root != null ? 1 : 0;

        public static void NotifyOpened()
        {
            if (_root != null) return;
            _root = new GameObject(RootName);
            _orbitAngleDeg = 0f;
        }

        public static void Step(float realDt)
        {
            if (_root == null || realDt <= 0f || PresentationAccess.MotionReduced) return;
            _orbitAngleDeg = Mathf.Repeat(_orbitAngleDeg + OrbitDegPerSecond * realDt, 360f);
        }

        public static void NotifyClosed()
        {
            if (_root != null)
            {
                Object.DestroyImmediate(_root);
                _root = null;
            }
            _orbitAngleDeg = 0f;
        }
    }
}
