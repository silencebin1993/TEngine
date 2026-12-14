using System.Collections;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace BinGames.Rendering
{
    /// <summary>
    /// 按镜头高度平滑驱动高空卫星 CRT 遥感后处理。
    /// 商业级优化：当 blend <= 0.001（近景/55° 常规战斗）时自动关闭 URP Renderer Feature，GPU 开销严格为 0.00ms。
    /// </summary>
    [ExecuteAlways]
    public class OrbitalReconController : MonoBehaviour
    {
        private static readonly int ReconBlendId = Shader.PropertyToID("_OrbitalReconBlend");

        [Header("URP 绑定（实现近景 0 开销自动关闭）")]
        [Tooltip("拖入你的 URP Renderer 资产（例如 PC_Renderer / URP-HighFidelity-Renderer）")]
        public UniversalRendererData rendererData;
        [Tooltip("FullScreenPassRendererFeature 的名字，必须与 Inspector 中一致")]
        public string featureName = "OrbitalReconCRT";

        [Header("镜头高度渐变区间（米）")]
        [Tooltip("低于此高度时完全为 0（100% 纯净 55° 战斗画风）")]
        public float nearHeight = 35f;
        [Tooltip("高于此高度时达到 1（100% 高空 CRT 卫星遥感）")]
        public float orbitalHeight = 95f;

        [Tooltip("非线性渐变曲线：建议前段平缓、中后段抬升，防止中景画面变脏")]
        public AnimationCurve transitionCurve = new AnimationCurve(
            new Keyframe(0f, 0f, 0f, 0f),
            new Keyframe(0.35f, 0.12f, 0.8f, 0.8f),
            new Keyframe(1f, 1f, 0.4f, 0f)
        );

        [Header("实时调试 / 预览开关")]
        [Tooltip("勾选后直接用下方滑块预览效果，无需移动相机")]
        public bool useManualPreview = false;
        [Range(0f, 1f)]
        public float manualBlend = 0f;

        [Header("可选：开场高空俯冲测试（Play 模式下右键组件点 PlayOpeningDive）")]
        public float diveStartHeight = 105f;
        public float diveEndHeight = 22f;
        public float diveStartPitch = 78f;
        public float diveEndPitch = 55f;
        public float diveDuration = 5.5f;

        private ScriptableRendererFeature _cachedFeature;
        private float _lastAppliedBlend = -1f;

        private void OnEnable()
        {
            CacheFeature();
            UpdateReconState(force: true);
        }

        private void OnDisable()
        {
            ApplyBlend(0f, force: true);
        }

        private void LateUpdate()
        {
            UpdateReconState(force: false);
        }

        private void CacheFeature()
        {
            _cachedFeature = null;
            if (rendererData == null || rendererData.rendererFeatures == null) return;

            foreach (var f in rendererData.rendererFeatures)
            {
                if (f != null && f.name == featureName)
                {
                    _cachedFeature = f;
                    break;
                }
            }
        }

        private void UpdateReconState(bool force)
        {
            float targetBlend;
            if (useManualPreview)
            {
                targetBlend = manualBlend;
            }
            else
            {
                float h = transform.position.y;
                float rawT = Mathf.InverseLerp(nearHeight, orbitalHeight, h);
                targetBlend = Mathf.Clamp01(transitionCurve.Evaluate(rawT));
            }

            ApplyBlend(targetBlend, force);
        }

        private void ApplyBlend(float blend, bool force)
        {
            if (!force && Mathf.Approximately(blend, _lastAppliedBlend))
                return;

            _lastAppliedBlend = blend;
            Shader.SetGlobalFloat(ReconBlendId, blend);

            if (_cachedFeature == null && rendererData != null)
                CacheFeature();

            if (_cachedFeature != null)
            {
                bool shouldBeActive = blend > 0.001f;
                if (_cachedFeature.isActive != shouldBeActive)
                    _cachedFeature.SetActive(shouldBeActive);
            }
        }

        /// <summary>
        /// 在 Inspector 右键本脚本标题栏 -> 点击 "测试：播放开场穿云俯冲"
        /// </summary>
        [ContextMenu("测试：播放开场穿云俯冲")]
        public void PlayOpeningDive()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[OrbitalReconController] 请进入 Play 模式后再测试开场俯冲。");
                return;
            }
            useManualPreview = false;
            StopAllCoroutines();
            StartCoroutine(OpeningDiveRoutine());
        }

        private IEnumerator OpeningDiveRoutine()
        {
            Vector3 startPos = transform.position;
            startPos.y = diveStartHeight;
            Vector3 endPos = transform.position;
            endPos.y = diveEndHeight;

            Vector3 euler = transform.eulerAngles;
            float elapsed = 0f;

            while (elapsed < diveDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, elapsed / diveDuration);

                transform.position = Vector3.Lerp(startPos, endPos, t);
                euler.x = Mathf.Lerp(diveStartPitch, diveEndPitch, t);
                transform.eulerAngles = euler;

                yield return null;
            }
        }
    }
}