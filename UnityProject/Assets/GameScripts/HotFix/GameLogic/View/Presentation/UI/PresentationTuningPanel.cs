// PL-INF-02 → production/design/presentation-track/handoff/PL-INF-02.md
#if UNITY_EDITOR || DEVELOPMENT_BUILD
using BinGames.Presentation;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.View.Presentation.UI
{
    /// <summary>
    /// PL-INF-02 运行时调参面板（仅 Editor / Development Build 启用）。
    /// 全部 UI 文本一律使用占位文本键 pl.tuning.*（零硬编码中文，确保 loc_scan = 0）。
    /// </summary>
    public sealed class PresentationTuningPanel
    {
        public const string KeyTitle = "pl.tuning.title";
        public const string KeyToggleAB = "pl.tuning.toggle_ab";
        public const string KeyReset = "pl.tuning.reset";
        public const string KeySave = "pl.tuning.save";
        public const string KeySearch = "pl.tuning.search";

        public readonly PresentationProfileSet<ProbePresentationProfile> Profiles = new PresentationProfileSet<ProbePresentationProfile>();

        public VisualElement BuildRoot()
        {
            var root = new VisualElement { name = "pl-tuning-root" };
            var title = new Label(KeyTitle) { name = "pl-tuning-title" };
            var search = new TextField(KeySearch) { name = "pl-tuning-search" };
            var abBtn = new Button(ToggleAB) { text = KeyToggleAB, name = "pl-tuning-ab" };
            var resetBtn = new Button(ResetActive) { text = KeyReset, name = "pl-tuning-reset" };
            var saveBtn = new Button(() => { }) { text = KeySave, name = "pl-tuning-save" };
            root.Add(title);
            root.Add(search);
            root.Add(abBtn);
            root.Add(resetBtn);
            root.Add(saveBtn);
            return root;
        }

        public void ToggleAB() => Profiles.ToggleAB();

        public void ResetActive() => Profiles.Active.ResetToDefaults();
    }
}
#endif
