// PL-UI-01 → production/design/presentation-track/handoff/PL-UI-01.md
using BinGames.Presentation;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-UI-01 UI Toolkit 动效预设（不改 UXML/USS、不碰布局属性）。
    /// 结束时一律将 opacity/scale/translate 复位为 StyleKeyword.Null，避免残留内联样式。
    /// ReducedMotion 开启时 0ms 直达终值。
    /// </summary>
    public static class UiMotion
    {
        public const int OpenMs = 150;
        public const int PressMs = 120;
        public const int HoverMs = 80;
        public const int ToastInMs = 200;
        public const int ToastStaggerMs = 40;
        public const int MaxCountMs = 400;

        public static void ResetInlineStyles(VisualElement el)
        {
            if (el == null) return;
            el.style.opacity = StyleKeyword.Null;
            el.style.scale = StyleKeyword.Null;
            el.style.translate = StyleKeyword.Null;
        }

        public static void PlayOpen(VisualElement el)
        {
            if (el == null) return;
            if (PresentationAccess.MotionReduced)
            {
                ResetInlineStyles(el);
                return;
            }
            el.style.opacity = 0f;
            el.style.scale = new Scale(new Vector3(0.96f, 0.96f, 1f));
            el.schedule.Execute(() => ResetInlineStyles(el)).StartingIn(OpenMs);
        }

        public static void PlayPress(VisualElement el)
        {
            if (el == null) return;
            if (PresentationAccess.MotionReduced)
            {
                ResetInlineStyles(el);
                return;
            }
            el.style.scale = new Scale(new Vector3(0.95f, 0.95f, 1f));
            el.schedule.Execute(() => ResetInlineStyles(el)).StartingIn(PressMs);
        }

        public static void PlayHover(VisualElement el)
        {
            if (el == null) return;
            if (PresentationAccess.MotionReduced)
            {
                ResetInlineStyles(el);
                return;
            }
            el.style.translate = new Translate(0f, -2f, 0f);
            el.schedule.Execute(() => ResetInlineStyles(el)).StartingIn(HoverMs);
        }

        public static void PlayToastIn(VisualElement el, int index)
        {
            if (el == null) return;
            if (PresentationAccess.MotionReduced)
            {
                ResetInlineStyles(el);
                return;
            }
            el.style.opacity = 0f;
            el.style.translate = new Translate(24f, 0f, 0f);
            long delay = ToastInMs + (long)Mathf.Max(0, index) * ToastStaggerMs;
            el.schedule.Execute(() => ResetInlineStyles(el)).StartingIn(delay);
        }

        public static float SampleCountValue(float from, float to, float t01) =>
            Mathf.Lerp(from, to, Mathf.Clamp01(t01));
    }
}
