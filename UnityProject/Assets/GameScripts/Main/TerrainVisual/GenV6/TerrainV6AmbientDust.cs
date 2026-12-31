using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 轻量吉卜力暖白蒲公英与日光光尘粒子系统（<= 96 粒子、1 DrawCall、0 碰撞、0 阴影、ZWrite Off、不压暗自发光）。
    /// 彻底取代旧版大灰沙片，随盛行风向轻盈飘浮，在 Shutdown 时成对销毁。
    /// </summary>
    public sealed class TerrainV6AmbientDust : System.IDisposable
    {
        public const int MaxDustParticles = 96;
        private const float BaseEmissionRate = 14f;
        private const float BaseMaterialAlpha = 0.55f;
        private static readonly int PropBaseColor = Shader.PropertyToID("_BaseColor");
        private static readonly int PropColor = Shader.PropertyToID("_Color");
        private static readonly Color BaseTint = new Color(1.00f, 0.96f, 0.84f, BaseMaterialAlpha);

        private readonly GameObject _go;
        private readonly ParticleSystem _ps;
        private readonly Material _mat;
        private float _fade01 = 1f;
        private float _lastAppliedFade01 = 1f;
        private bool _disposed;

        public GameObject GameObject => _go;
        public bool IsActive => _go != null && _go.activeSelf;

        public TerrainV6AmbientDust(Transform parent)
        {
            _go = new GameObject("TerrainV6_AmbientDust");
            if (parent != null) _go.transform.SetParent(parent, false);

            _ps = _go.AddComponent<ParticleSystem>();
            var main = _ps.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = MaxDustParticles;
            main.startLifetime = new ParticleSystem.MinMaxCurve(5.0f, 8.5f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.18f, 0.55f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.08f, 0.22f); // 纤细暖白蒲公英/日光光尘，彻底告别旧大灰沙片
            main.startColor = new Color(1.00f, 0.96f, 0.84f, 0.42f);
            main.gravityModifier = -0.008f;

            var emission = _ps.emission;
            emission.enabled = true;
            emission.rateOverTime = 14f;

            var shape = _ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(72f, 4.2f, 72f);
            shape.position = new Vector3(0f, 2.4f, 0f);

            var vel = _ps.velocityOverLifetime;
            vel.enabled = true;
            vel.space = ParticleSystemSimulationSpace.World;
            vel.x = new ParticleSystem.MinMaxCurve(1.1f, 2.1f);
            vel.y = new ParticleSystem.MinMaxCurve(0.04f, 0.22f);
            vel.z = new ParticleSystem.MinMaxCurve(0.6f, 1.3f);

            var col = _ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(new Color(1.00f, 0.97f, 0.86f), 0f), new GradientColorKey(new Color(1.00f, 0.95f, 0.80f), 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.45f, 0.22f), new GradientAlphaKey(0.38f, 0.78f), new GradientAlphaKey(0f, 1f) });
            col.color = grad;

            var psr = _go.GetComponent<ParticleSystemRenderer>();
            psr.shadowCastingMode = ShadowCastingMode.Off;
            psr.receiveShadows = false;
            psr.renderMode = ParticleSystemRenderMode.Billboard;

            Shader shader = Shader.Find("Universal Render Pipeline/Particles/Unlit")
                            ?? Shader.Find("Sprites/Default");
            if (shader != null)
            {
                _mat = new Material(shader)
                {
                    name = "TerrainV6_AmbientDustMat",
                    enableInstancing = false,
                };
                if (_mat.HasProperty("_BaseColor")) _mat.SetColor("_BaseColor", new Color(1.00f, 0.96f, 0.84f, 0.55f));
                if (_mat.HasProperty("_Color")) _mat.SetColor("_Color", new Color(1.00f, 0.96f, 0.84f, 0.55f));
                if (_mat.HasProperty("_Surface")) _mat.SetFloat("_Surface", 1f); // Transparent
                if (_mat.HasProperty("_ZWrite")) _mat.SetFloat("_ZWrite", 0f);
                if (_mat.HasProperty("_SrcBlend")) _mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                if (_mat.HasProperty("_DstBlend")) _mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                _mat.renderQueue = 3010;
                psr.sharedMaterial = _mat;
            }
        }

        public void Follow(Vector3 focusWorldPos, float daylight01)
        {
            if (_disposed || _go == null) return;
            _go.transform.position = new Vector3(focusWorldPos.x, focusWorldPos.y, focusWorldPos.z);
            float alpha = Mathf.Lerp(0.08f, 0.46f, Mathf.Clamp01(daylight01)) * _fade01;
            var main = _ps.main;
            main.startColor = new Color(1.00f, 0.96f, 0.84f, alpha);
            // 随生态盛行风同步光尘飘移方向（零 Sim 程序集依赖）
            Vector2 wDir = TerrainEcologyProfile.ActiveWindDir;
            var vel = _ps.velocityOverLifetime;
            vel.x = new ParticleSystem.MinMaxCurve(wDir.x * 1.1f, wDir.x * 2.2f);
            vel.z = new ParticleSystem.MinMaxCurve(wDir.y * 1.1f, wDir.y * 2.2f);
        }

        /// <summary>平滑调节光尘发射速率与材质透明度（不切换 SetActive，避免现存粒子瞬间蒸发）。</summary>
        public void SetFade01(float fade01)
        {
            if (_disposed || _go == null || _ps == null) return;
            float clamped = Mathf.Clamp01(fade01);
            if (Mathf.Abs(clamped - _lastAppliedFade01) < 0.001f) return;
            _fade01 = clamped;
            _lastAppliedFade01 = clamped;

            var emission = _ps.emission;
            if (clamped <= 0.005f)
            {
                emission.rateOverTime = 0f;
                emission.enabled = false;
            }
            else
            {
                emission.enabled = true;
                emission.rateOverTime = BaseEmissionRate * clamped;
            }

            if (_mat != null)
            {
                Color c = BaseTint;
                c.a = BaseMaterialAlpha * clamped;
                if (_mat.HasProperty(PropBaseColor)) _mat.SetColor(PropBaseColor, c);
                if (_mat.HasProperty(PropColor)) _mat.SetColor(PropColor, c);
            }
        }

        public void SetVisible(bool visible)
        {
            if (_disposed || _go == null) return;
            if (_go.activeSelf != visible) _go.SetActive(visible);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_go != null)
            {
                if (Application.isPlaying) Object.Destroy(_go);
                else Object.DestroyImmediate(_go);
            }
            if (_mat != null)
            {
                if (Application.isPlaying) Object.Destroy(_mat);
                else Object.DestroyImmediate(_mat);
            }
        }
    }
}
