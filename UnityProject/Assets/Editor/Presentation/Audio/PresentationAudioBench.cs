// PL-AUD-01 → production/design/presentation-track/handoff/PL-AUD-01.md
using GameLogic.View.Presentation.Audio;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>PL-AUD-01 音频框架试听台（不新增音频资产，仅测试声部池、声像与闪避状态）。</summary>
    public sealed class PresentationAudioBench : EditorWindow
    {
        private string _sfxId = "sfx_warning_alert";
        private float _viewportX = 0.5f;
        private PresentationAudioPriority _priority = PresentationAudioPriority.Combat;

        [MenuItem("QA/表现泳道/音频试听台")]
        public static void Open()
        {
            GetWindow<PresentationAudioBench>("音频试听台");
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("PL-AUD-01 音频声部池状态", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("战斗声部占用", $"{PresentationAudio.GetActiveVoiceCount(false)} / {PresentationAudio.CombatPoolSize}");
            EditorGUILayout.LabelField("UI 声部占用", $"{PresentationAudio.GetActiveVoiceCount(true)} / {PresentationAudio.UiPoolSize}");
            EditorGUILayout.LabelField("活动循环数", PresentationAudio.ActiveLoopCount.ToString());
            EditorGUILayout.LabelField("丢弃 / 抢占", $"{PresentationAudio.DroppedCount} / {PresentationAudio.StolenCount}");
            EditorGUILayout.LabelField("当前闪避系数", PresentationAudio.CurrentDuckFactor.ToString("F2"));
            _sfxId = EditorGUILayout.TextField("音效 ID", _sfxId);
            _viewportX = EditorGUILayout.Slider("屏幕横坐标 (0=左, 1=右)", _viewportX, 0f, 1f);
            _priority = (PresentationAudioPriority)EditorGUILayout.EnumPopup("优先级", _priority);
            if (GUILayout.Button("触发测试音"))
            {
                PresentationAudio.Install();
                PresentationAudio.TryPlay(_sfxId, TEngine.AudioType.Sound, 1f, null, _priority, 0.8f,
                    PresentationAudio.ComputePanFromViewportX(_viewportX));
            }
            if (GUILayout.Button("推进 0.25s"))
            {
                PresentationAudio.Tick(0.25f);
            }
            if (GUILayout.Button("清空声部与循环"))
            {
                PresentationAudio.ResetAll();
            }
        }
    }
}
