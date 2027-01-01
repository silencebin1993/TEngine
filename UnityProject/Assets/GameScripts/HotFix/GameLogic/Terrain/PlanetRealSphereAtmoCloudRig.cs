using System;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 真 3D 球面双层高细分云壳与瑞利大气壳控制器（绑定 PlanetRealSphereAtmoCloudV6）：
    /// - 云壳（_LayerMode = 0）：半径 = R + cloudAltitudeM（80..420m 实时跟随调参台），双面穿云柔和羽化；
    /// - 大气壳（_LayerMode = 1）：半径 = R * (1 + atmoThickness)，外缘三次方归零羽化入黑空（无硬蓝圆框）。
    /// </summary>
    public sealed class PlanetRealSphereAtmoCloudRig : IDisposable
    {
        public const string ShaderName = "BinGames/Terrain/PlanetRealSphereAtmoCloudV6";

        private static readonly int PropLayerMode = Shader.PropertyToID("_LayerMode");
        private static readonly int PropSunDir = Shader.PropertyToID("_SunDir");
        private static readonly int PropSunColor = Shader.PropertyToID("_SunColor");
        private static readonly int PropDayFactor = Shader.PropertyToID("_DayFactor");
        private static readonly int PropCloudOpacity = Shader.PropertyToID("_CloudOpacity");
        private static readonly int PropAtmoIntensity = Shader.PropertyToID("_AtmoIntensity");
        private static readonly int PropAtmoPower = Shader.PropertyToID("_AtmoPower");
        private static readonly int PropSrcBlend = Shader.PropertyToID("_SrcBlend");
        private static readonly int PropDstBlend = Shader.PropertyToID("_DstBlend");
        private static readonly int PropZWrite = Shader.PropertyToID("_ZWrite");
        private static readonly int PropCull = Shader.PropertyToID("_Cull");
        private static readonly int PropCloudAltM = Shader.PropertyToID("_CloudAltM");

        private readonly GameObject _rootGo;
        private readonly GameObject _cloudGo;
        private readonly GameObject _atmoGo;
        private readonly Mesh _cloudMesh;
        private readonly Mesh _atmoMesh;
        private readonly Material _cloudMat;
        private readonly Material _atmoMat;
        private Vector3 _viewOriginOffset;
        private bool _userVisible = true;
        private bool _disposed;

        public GameObject CloudShellGo => _cloudGo;
        public GameObject AtmosphereShellGo => _atmoGo;
        public float EffectiveCloudAltitudeM { get; private set; } = 190f;
        public Vector3 ViewOriginOffset => _viewOriginOffset;
        public bool IsValid => !_disposed && _cloudMat != null && _atmoMat != null;

        /// <summary>同步浮动原点偏移（WorldPlanetView._root 重设 ViewOrigin 后调用）。</summary>
        public void SetViewOriginOffset(Vector3 viewOriginOffset)
        {
            _viewOriginOffset = viewOriginOffset;
        }

        /// <summary>显式控制云壳与瑞利大气壳整体可见性。</summary>
        public void SetVisible(bool visible)
        {
            _userVisible = visible;
            if (_rootGo != null && !visible && _rootGo.activeSelf)
            {
                _rootGo.SetActive(false);
            }
        }

        public PlanetRealSphereAtmoCloudRig(Transform parent)
        {
            _rootGo = new GameObject("TerrainV6_RealSphereAtmoCloudRig");
            if (parent != null)
            {
                _rootGo.transform.SetParent(parent, false);
            }

            Shader shader = Shader.Find(ShaderName);
            _cloudMesh = BuildUnitSphereMesh("RealSphere_CloudShell", 96, 64);
            _atmoMesh = BuildUnitSphereMesh("RealSphere_AtmosphereShell", 80, 56);

            _cloudGo = new GameObject("CloudShell");
            _cloudGo.transform.SetParent(_rootGo.transform, false);
            var cf = _cloudGo.AddComponent<MeshFilter>();
            var cr = _cloudGo.AddComponent<MeshRenderer>();
            cf.sharedMesh = _cloudMesh;
            cr.shadowCastingMode = ShadowCastingMode.Off;
            cr.receiveShadows = false;

            _atmoGo = new GameObject("AtmosphereShell");
            _atmoGo.transform.SetParent(_rootGo.transform, false);
            var af = _atmoGo.AddComponent<MeshFilter>();
            var ar = _atmoGo.AddComponent<MeshRenderer>();
            af.sharedMesh = _atmoMesh;
            ar.shadowCastingMode = ShadowCastingMode.Off;
            ar.receiveShadows = false;

            if (shader != null)
            {
                _cloudMat = new Material(shader)
                {
                    name = "TerrainV6_RealSphereCloudMat",
                    enableInstancing = false,
                    renderQueue = (int)RenderQueue.Transparent + 2,
                };
                _cloudMat.SetFloat(PropLayerMode, 0f);
                _cloudMat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
                _cloudMat.SetFloat(PropDstBlend, (float)BlendMode.OneMinusSrcAlpha);
                _cloudMat.SetFloat(PropZWrite, 0f);
                _cloudMat.SetFloat(PropCull, (float)CullMode.Off);
                cr.sharedMaterial = _cloudMat;

                _atmoMat = new Material(shader)
                {
                    name = "TerrainV6_RealSphereAtmoMat",
                    enableInstancing = false,
                    renderQueue = (int)RenderQueue.Transparent + 10,
                };
                _atmoMat.SetFloat(PropLayerMode, 1f);
                _atmoMat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
                _atmoMat.SetFloat(PropDstBlend, (float)BlendMode.One);
                _atmoMat.SetFloat(PropZWrite, 0f);
                _atmoMat.SetFloat(PropCull, (float)CullMode.Back);
                ar.sharedMaterial = _atmoMat;
            }
        }

        public void UpdateForView(
            Camera cam,
            Vector3 sphereCenterWS,
            float radiusM,
            float cloudAltitudeM,
            float dayFactor01,
            Vector3 sunDir,
            Color sunColor,
            float visibility01 = 1f)
        {
            if (_disposed || _rootGo == null) return;

            float vis = Mathf.Clamp01(visibility01);
            bool active = _userVisible && vis > 0.002f;
            if (_rootGo.activeSelf != active)
            {
                _rootGo.SetActive(active);
            }
            if (!active) return;

            float safeR = Mathf.Max(100f, radiusM);
            float safeCloudAlt = Mathf.Clamp(cloudAltitudeM, 80f, 420f);
            float camAlt = cam != null
                ? Mathf.Max(0f, Vector3.Distance(cam.transform.position, sphereCenterWS) - safeR)
                : 0f;

            // 低空(<350m)保留配置云高供仰望穿云；升入轨道(350->1500m)平滑收拢至行星卫星比例(约3.6%*R)，杜绝云壳脱壳悬在真空中
            float orbitCloudAlt = Mathf.Clamp(safeR * 0.036f, 28f, safeR * 0.048f);
            float altBlend = SmoothStep01(350f, 1500f, camAlt);
            float effCloudAlt = Mathf.Lerp(safeCloudAlt, orbitCloudAlt, altBlend);
            EffectiveCloudAltitudeM = effCloudAlt;

            TerrainSeamlessRuntimeConfig cfg = TerrainSeamlessRuntimeConfig.Current;
            float atmoThick = (cfg.IsInitialized && !float.IsNaN(cfg.OrbitalAtmoThickness) && cfg.OrbitalAtmoThickness > 0.001f)
                ? Mathf.Clamp(cfg.OrbitalAtmoThickness, 0.015f, 0.16f)
                : 0.068f;
            float atmoInt = (cfg.IsInitialized && !float.IsNaN(cfg.OrbitalAtmoIntensity) && cfg.OrbitalAtmoIntensity >= 0f)
                ? Mathf.Clamp(cfg.OrbitalAtmoIntensity, 0f, 2.5f)
                : 1.18f;
            float atmoPow = (cfg.IsInitialized && !float.IsNaN(cfg.OrbitalAtmoFresnelPower) && cfg.OrbitalAtmoFresnelPower > 0.1f)
                ? Mathf.Clamp(cfg.OrbitalAtmoFresnelPower, 1.2f, 7.0f)
                : 3.6f;

            // 硬约束：大气外包壳始终完整包裹云壳，绝不出现云泡突出大气层外
            float cloudR = safeR + effCloudAlt;
            float atmoOuterR = Mathf.Max(safeR * (1f + atmoThick), cloudR + safeR * 0.052f);

            // 若挂于 WorldPlanetView._root 下，写入 localPosition 以严格随 ViewOrigin 平移零漂移
            if (_rootGo.transform.parent != null)
            {
                _rootGo.transform.localPosition = sphereCenterWS - _viewOriginOffset;
            }
            else
            {
                _rootGo.transform.position = sphereCenterWS;
            }
            _cloudGo.transform.localScale = Vector3.one * cloudR;
            _atmoGo.transform.localScale = Vector3.one * atmoOuterR;
            Shader.SetGlobalFloat(PropCloudAltM, effCloudAlt);

            // 中空 AGL 150..500m 保持绝对透明清澈不糊屏，升入高空 (>500m) 平滑浮现真实 3D 云壳与瑞利大气
            float cloudAltGate = SmoothStep01(500f, 920f, camAlt);
            float atmoAltGate = SmoothStep01(420f, 960f, camAlt);

            Vector3 nSunDir = sunDir.sqrMagnitude > 1e-6f ? sunDir.normalized : new Vector3(-0.42f, 0.62f, 0.66f).normalized;
            Vector4 sunVec = new Vector4(nSunDir.x, nSunDir.y, nSunDir.z, 0f);
            float day = Mathf.Clamp01(dayFactor01);

            if (_cloudMat != null)
            {
                _cloudMat.SetVector(PropSunDir, sunVec);
                _cloudMat.SetColor(PropSunColor, sunColor);
                _cloudMat.SetFloat(PropDayFactor, day);
                _cloudMat.SetFloat(PropCloudOpacity, 0.88f * vis * cloudAltGate);
            }
            if (_atmoMat != null)
            {
                _atmoMat.SetVector(PropSunDir, sunVec);
                _atmoMat.SetColor(PropSunColor, sunColor);
                _atmoMat.SetFloat(PropDayFactor, day);
                _atmoMat.SetFloat(PropAtmoIntensity, atmoInt * vis * atmoAltGate);
                _atmoMat.SetFloat(PropAtmoPower, atmoPow);
            }
        }

        private static Mesh BuildUnitSphereMesh(string name, int lonSegs, int latSegs)
        {
            int vertCount = (lonSegs + 1) * (latSegs + 1);
            int triCount = lonSegs * latSegs * 2;
            var verts = new Vector3[vertCount];
            var nrms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[triCount * 3];

            int vi = 0;
            for (int lat = 0; lat <= latSegs; lat++)
            {
                float v = (float)lat / latSegs;
                float theta = v * Mathf.PI;
                float sinT = Mathf.Sin(theta);
                float cosT = Mathf.Cos(theta);

                for (int lon = 0; lon <= lonSegs; lon++)
                {
                    float u = (float)lon / lonSegs;
                    float phi = u * Mathf.PI * 2f;
                    float x = -Mathf.Cos(phi) * sinT;
                    float y = cosT;
                    float z = Mathf.Sin(phi) * sinT;
                    var p = new Vector3(x, y, z);
                    verts[vi] = p;
                    nrms[vi] = p;
                    uvs[vi] = new Vector2(u, v);
                    vi++;
                }
            }

            int ti = 0;
            int stride = lonSegs + 1;
            for (int lat = 0; lat < latSegs; lat++)
            {
                for (int lon = 0; lon < lonSegs; lon++)
                {
                    int i00 = lat * stride + lon;
                    int i10 = i00 + 1;
                    int i01 = i00 + stride;
                    int i11 = i01 + 1;
                    // Unity 左手系外正面 CCW
                    tris[ti++] = i00;
                    tris[ti++] = i10;
                    tris[ti++] = i11;
                    tris[ti++] = i00;
                    tris[ti++] = i11;
                    tris[ti++] = i01;
                }
            }

            var mesh = new Mesh
            {
                name = name,
                indexFormat = vertCount > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16,
            };
            mesh.SetVertices(verts);
            mesh.SetNormals(nrms);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DestroyObj(_cloudMat);
            DestroyObj(_atmoMat);
            DestroyObj(_cloudMesh);
            DestroyObj(_atmoMesh);
            DestroyObj(_rootGo);
        }

        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(1e-4f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        private static void DestroyObj(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
