// PL-INF-02 → production/design/presentation-track/handoff/PL-INF-02.md
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>PL-INF-02 参数档位基类（支持 JSON 往返、坏 JSON 回退默认值、零 GC A/B 切换）。</summary>
    [Serializable]
    public abstract class PresentationProfile
    {
        public string ProfileName = "Default";
        public abstract PresentationProfile Clone();
        public abstract void ResetToDefaults();
    }

    /// <summary>通用数值验证档位（供自检与调参面板 A/B 演练）。</summary>
    [Serializable]
    public sealed class ProbePresentationProfile : PresentationProfile
    {
        [Range(0f, 2f)] public float Intensity = 1.0f;
        [Range(0.1f, 5f)] public float Speed = 1.2f;
        [Range(0f, 10f)] public float Scale = 1.0f;

        public override PresentationProfile Clone() => new ProbePresentationProfile
        {
            ProfileName = ProfileName,
            Intensity = Intensity,
            Speed = Speed,
            Scale = Scale,
        };

        public override void ResetToDefaults()
        {
            ProfileName = "Default";
            Intensity = 1.0f;
            Speed = 1.2f;
            Scale = 1.0f;
        }
    }

    /// <summary>PL-INF-02 档位集：管理命名档位、当前档与 A/B 双槽零 GC 切换。</summary>
    public sealed class PresentationProfileSet<T> where T : PresentationProfile, new()
    {
        public T SlotA { get; private set; }
        public T SlotB { get; private set; }
        public bool UsingSlotB { get; private set; }
        public T Active => UsingSlotB ? SlotB : SlotA;
        public int Revision { get; private set; }

        public PresentationProfileSet(T slotA = null, T slotB = null)
        {
            SlotA = slotA ?? new T();
            SlotB = slotB ?? new T();
        }

        public void ToggleAB()
        {
            UsingSlotB = !UsingSlotB;
            Revision++;
        }

        public void SelectSlot(bool useB)
        {
            if (UsingSlotB != useB)
            {
                UsingSlotB = useB;
                Revision++;
            }
        }

        public static string ToJson(T profile) => JsonUtility.ToJson(profile ?? new T(), true);

        public static T FromJsonOrDefault(string json)
        {
            var fallback = new T();
            fallback.ResetToDefaults();
            if (string.IsNullOrWhiteSpace(json))
            {
                return fallback;
            }
            try
            {
                T parsed = JsonUtility.FromJson<T>(json);
                return parsed ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }
    }
}
