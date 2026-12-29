// 瞬态爆炸动态点光池：全局最多 6 盏无阴影 Point Light，仅 High/VeryHigh/Ultra 画质激活，零 GC 复用。
using System;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// 全局受控的瞬态爆炸火光 Point Light 池（严禁将 Light 组件挂入任何 VFX 预制体）。
    /// - 全局上限 6 盏，阴影恒关闭（LightShadows.None）；
    /// - 仅在 QualitySettings.GetQualityLevel() >= 3（High / VeryHigh / Ultra）时激活；
    /// - 按优先级与最老槽位抢占，指数衰减 intensity * exp(-k * t) 到期自动熄灭；
    /// - 运行期惰性挂载 DontSave 隐藏根与轻量自动驱动组件，支持外部显式 Tick 且避免同帧双算。
    /// </summary>
    public static class TransientExplosionLightPool
    {
        public const int MaxLights = 6;
        public const int MinQualityLevelForLights = 3; // High / VeryHigh / Ultra
        private const string RootName = "[TransientExplosionLightPool]";
        private const float AttenuationEndFactor = 4.60517f; // exp(-4.60517) ~= 0.01

        private struct FlashSlot
        {
            public bool Active;
            public int Priority;
            public long Sequence;
            public float BaseIntensity;
            public float DecayRate;
            public float Elapsed;
            public float Duration;
        }

        private static readonly FlashSlot[] Slots = new FlashSlot[MaxLights];
        private static readonly Light[] Lights = new Light[MaxLights];
        private static GameObject _root;
        private static Transform _customParent;
        private static bool _initialized;
        private static int _activeCount;
        private static long _nextSequence = 1;
        private static int _lastExplicitTickFrame = -1;

        /// <summary>当前正在发光衰减的活动点光数量（0..6）。</summary>
        public static int ActiveCount => _activeCount;

        /// <summary>设置点光池容器父节点（传 null 恢复默认独立根）。</summary>
        public static void SetParent(Transform parent)
        {
            _customParent = parent;
            if (_root != null)
            {
                _root.transform.SetParent(parent, false);
            }
        }

        /// <summary>触发一盏瞬态爆炸火光；高优先级或最老同优先级槽位抢占，零 GC。</summary>
        public static void SpawnFlash(
            Vector3 position,
            Color color,
            float intensity,
            float range,
            float duration,
            int priority = 1,
            float flashScale = 1f)
        {
            if (QualitySettings.GetQualityLevel() < MinQualityLevelForLights)
            {
                return;
            }
            if (intensity <= 0f || range <= 0f || duration <= 0f || flashScale <= 0f)
            {
                return;
            }

            EnsureInitialized();
            if (!_initialized)
            {
                return;
            }

            int targetIdx = FindSlotForSpawn(priority);
            if (targetIdx < 0)
            {
                return;
            }

            Light light = Lights[targetIdx];
            if (light == null)
            {
                return;
            }

            bool wasActive = Slots[targetIdx].Active;
            float scaledIntensity = intensity * flashScale;
            float safeDuration = Mathf.Max(duration, 0.02f);

            Slots[targetIdx] = new FlashSlot
            {
                Active = true,
                Priority = priority,
                Sequence = _nextSequence++,
                BaseIntensity = scaledIntensity,
                DecayRate = AttenuationEndFactor / safeDuration,
                Elapsed = 0f,
                Duration = safeDuration,
            };

            if (!wasActive)
            {
                _activeCount++;
            }

            Transform t = light.transform;
            t.position = position;
            light.color = color;
            light.range = range;
            light.intensity = scaledIntensity;
            light.shadows = LightShadows.None;
            light.enabled = true;
        }

        /// <summary>按时间推进所有活动点光的指数衰减，到期自动关闭。</summary>
        public static void Tick(float deltaTime)
        {
            if (Application.isPlaying)
            {
                _lastExplicitTickFrame = Time.frameCount;
            }
            TickInternal(deltaTime);
        }

        /// <summary>供 PlayMode 自动驱动组件调用，若本帧已有显式 Tick 则跳过以防双算。</summary>
        internal static void AutoTick(float deltaTime)
        {
            if (_lastExplicitTickFrame == Time.frameCount)
            {
                return;
            }
            TickInternal(deltaTime);
        }

        /// <summary>关闭并清空全部瞬态点光；EditMode 下同步销毁临时对象防止残留。</summary>
        public static void Clear()
        {
            for (int i = 0; i < MaxLights; i++)
            {
                Slots[i] = default;
                Light light = Lights[i];
                if (light != null)
                {
                    light.intensity = 0f;
                    light.enabled = false;
                }
            }
            _activeCount = 0;
            _lastExplicitTickFrame = -1;

            if (!Application.isPlaying && _root != null)
            {
                DestroyRoot();
            }
        }

        /// <summary>彻底销毁容器与全部点光（测试或卸载收尾用）。</summary>
        public static void Dispose()
        {
            Clear();
            DestroyRoot();
        }

        private static void TickInternal(float deltaTime)
        {
            if (_activeCount <= 0)
            {
                return;
            }
            if (QualitySettings.GetQualityLevel() < MinQualityLevelForLights)
            {
                DisableAllActive();
                return;
            }
            if (deltaTime < 0f)
            {
                deltaTime = 0f;
            }

            int stillActive = 0;
            for (int i = 0; i < MaxLights; i++)
            {
                if (!Slots[i].Active)
                {
                    continue;
                }

                Light light = Lights[i];
                if (light == null)
                {
                    Slots[i] = default;
                    continue;
                }

                float elapsed = Slots[i].Elapsed + deltaTime;
                Slots[i].Elapsed = elapsed;
                if (elapsed >= Slots[i].Duration)
                {
                    Slots[i] = default;
                    light.intensity = 0f;
                    light.enabled = false;
                }
                else
                {
                    light.intensity = Slots[i].BaseIntensity * Mathf.Exp(-Slots[i].DecayRate * elapsed);
                    stillActive++;
                }
            }
            _activeCount = stillActive;
        }

        private static void DisableAllActive()
        {
            for (int i = 0; i < MaxLights; i++)
            {
                Slots[i] = default;
                if (Lights[i] != null)
                {
                    Lights[i].intensity = 0f;
                    Lights[i].enabled = false;
                }
            }
            _activeCount = 0;
        }

        private static int FindSlotForSpawn(int incomingPriority)
        {
            for (int i = 0; i < MaxLights; i++)
            {
                if (!Slots[i].Active)
                {
                    return i;
                }
            }

            // 全部占满时：优先抢占最低优先级槽位；同优先级抢占最老槽位；绝不挤掉更高优先级闪光。
            int victim = -1;
            int worstPriority = int.MaxValue;
            long oldestSeq = long.MaxValue;
            for (int i = 0; i < MaxLights; i++)
            {
                int p = Slots[i].Priority;
                long seq = Slots[i].Sequence;
                if (p < worstPriority || (p == worstPriority && seq < oldestSeq))
                {
                    worstPriority = p;
                    oldestSeq = seq;
                    victim = i;
                }
            }

            if (victim >= 0 && incomingPriority >= worstPriority)
            {
                return victim;
            }
            return -1;
        }

        private static void EnsureInitialized()
        {
            if (_initialized && _root != null)
            {
                return;
            }

            _root = new GameObject(RootName)
            {
                hideFlags = HideFlags.DontSave,
            };
            if (_customParent != null)
            {
                _root.transform.SetParent(_customParent, false);
            }
            else if (Application.isPlaying)
            {
                UnityEngine.Object.DontDestroyOnLoad(_root);
            }

            if (Application.isPlaying)
            {
                _root.AddComponent<TransientExplosionLightPoolDriver>();
            }

            for (int i = 0; i < MaxLights; i++)
            {
                var child = new GameObject($"TransientFlash_{i}")
                {
                    hideFlags = HideFlags.DontSave,
                };
                child.transform.SetParent(_root.transform, false);

                var light = child.AddComponent<Light>();
                light.type = LightType.Point;
                light.shadows = LightShadows.None;
                light.renderMode = LightRenderMode.Auto;
                light.intensity = 0f;
                light.enabled = false;
                Lights[i] = light;
                Slots[i] = default;
            }

            _activeCount = 0;
            _initialized = true;
        }

        private static void DestroyRoot()
        {
            Array.Clear(Lights, 0, MaxLights);
            Array.Clear(Slots, 0, MaxLights);
            _activeCount = 0;
            _initialized = false;

            if (_root != null)
            {
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(_root);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(_root);
                }
                _root = null;
            }
        }
    }

    /// <summary>PlayMode 轻量自动衰减驱动组件（仅挂在 DontSave 池根上，不挂进任何特效预制体）。</summary>
    internal sealed class TransientExplosionLightPoolDriver : MonoBehaviour
    {
        private void Update()
        {
            TransientExplosionLightPool.AutoTick(Time.deltaTime);
        }

        private void OnDestroy()
        {
            TransientExplosionLightPool.Clear();
        }
    }
}
