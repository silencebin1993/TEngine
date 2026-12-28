using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 轻量贴地暖金低空风沙粒子系统（<= 100 粒子、1 DrawCall、0 碰撞、0 阴影、ZWrite Off、不压暗自发光）。
    /// 随镜头焦点移动，在 Shutdown 时成对销毁。
    /// </summary>
    public sealed class TerrainV6AmbientDust : System.IDisposable
    {
        public const int MaxDustParticles = 96;

        private readonly GameObject _go;
        private readonly ParticleSystem _ps;
        private readonly Material _mat;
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
            main.startLifetime = new ParticleSystem.MinMaxCurve(4.5f, 7.5f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.25f, 0.7f);
            main.startSize = new ParticleSystem.MinMaxCurve(1.4f, 3.6f);
            main.startColor = new Color(0.90f, 0.78f, 0.61f, 0.14f); // 低饱和暖金半透 #E6C79C
            main.gravityModifier = 0f;

            var emission = _ps.emission;
            emission.enabled = true;
            emission.rateOverTime = 16f;

            var shape = _ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(88f, 3.2f, 88f);
            shape.position = new Vector3(0f, 1.8f, 0f);

            var vel = _ps.velocityOverLifetime;
            vel.enabled = true;
            vel.space = ParticleSystemSimulationSpace.World;
            vel.x = new ParticleSystem.MinMaxCurve(2.2f, 3.4f);
            vel.y = new ParticleSystem.MinMaxCurve(-0.12f, 0.15f);
            vel.z = new ParticleSystem.MinMaxCurve(0.8f, 1.5f);

            var col = _ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(new Color(0.90f, 0.78f, 0.61f), 0f), new GradientColorKey(new Color(0.90f, 0.78f, 0.61f), 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.16f, 0.25f), new GradientAlphaKey(0.14f, 0.75f), new GradientAlphaKey(0f, 1f) });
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
                if (_mat.HasProperty("_BaseColor")) _mat.SetColor("_BaseColor", new Color(0.90f, 0.78f, 0.61f, 0.20f));
                if (_mat.HasProperty("_Color")) _mat.SetColor("_Color", new Color(0.90f, 0.78f, 0.61f, 0.20f));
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
            float alpha = Mathf.Lerp(0.05f, 0.16f, Mathf.Clamp01(daylight01));
            var main = _ps.main;
            main.startColor = new Color(0.90f, 0.78f, 0.61f, alpha);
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
