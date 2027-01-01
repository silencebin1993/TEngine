using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Campaign.Regions
{
    /// <summary>
    /// 机器的画面对象（被观察的地点才有）：负责点选命中（碰撞体上挂着本组件）与选中高亮。位置由内核的 Transform 同步作业每帧写入（插值）。
    /// </summary>
    public sealed class MachineView : MonoBehaviour
    {
        private const string SelectionRingName = "SelectionRing_Art";
        private static readonly Color SelectedColor = new Color(1f, 0.85f, 0.2f, 1f);
        private static readonly Color FormalSelectTint = new Color(1.22f, 1.28f, 1.35f, 1f);
        private static readonly Color FormalSelectEmission = new Color(0.22f, 0.44f, 0.52f, 1f);
        private static readonly Color SelectionRingColor = new Color(0.32f, 0.92f, 1.0f, 0.92f);

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");

        private static readonly Dictionary<int, MachineView> SelectedViews = new Dictionary<int, MachineView>();
        private static bool _staticEventsHooked;
        private static MaterialPropertyBlock _sharedHighlightMpb;
        private static Mesh _sharedRingMesh;
        private static Texture2D _sharedRingTex;
        private static Material _sharedRingMat;

        private Renderer _renderer;
        private Color _baseColor;
        private bool _isSelected;
        private bool _artHighlighted;
        private int _registeredHitboxId;
        private GameObject _selectionRing;

        public HomeValleyMachineMarker Marker { get; private set; }
        public int LogicId => Marker != null ? Marker.LogicId : 0;
        public bool IsSelected => _isSelected;
        public bool IsArtHighlighted => _artHighlighted;

        public void Initialize(Renderer renderer, Color baseColor)
        {
            _renderer = renderer;
            _baseColor = baseColor;
        }

        internal void Bind(HomeValleyMachineMarker marker) => Marker = marker;

        /// <summary>
        /// 能不能被左键点中（碰撞体开关）。阵亡的机器机身留在原地但不再接点选：否则活着的机器停在它身上时，左键先打到这具机身，
        /// 玩家点不中活机器、还会选中一台阵亡的（EMG4-CLEAN-01 修复轮 5，FGJ-M6R 实跑发现）。只在阵亡 / 挂表现时调，不逐帧。
        /// </summary>
        public void SetPickable(bool pickable)
        {
            foreach (Collider c in GetComponentsInChildren<Collider>(true))
            {
                c.enabled = pickable;
            }
        }

        public void SetSelected(bool selected)
        {
            _isSelected = selected;
            if (_renderer != null)
            {
                ViewMaterials.Recolor(_renderer, selected ? SelectedColor : _baseColor);
            }

            if (selected)
            {
                HookArtEvents(true);
                ApplyFormalSelectionHighlight(true);
            }
            else
            {
                ApplyFormalSelectionHighlight(false);
                HookArtEvents(false);
            }
        }

        private void HookArtEvents(bool subscribe)
        {
            if (subscribe)
            {
                if (this == null)
                {
                    return;
                }
                int id = gameObject.GetInstanceID();
                if (_registeredHitboxId != 0 && _registeredHitboxId != id)
                {
                    SelectedViews.Remove(_registeredHitboxId);
                }
                _registeredHitboxId = id;
                SelectedViews[id] = this;
                EnsureStaticHook(true);
            }
            else
            {
                if (_registeredHitboxId != 0)
                {
                    if (SelectedViews.TryGetValue(_registeredHitboxId, out MachineView existing)
                        && (existing == null || ReferenceEquals(existing, this)))
                    {
                        SelectedViews.Remove(_registeredHitboxId);
                    }
                    _registeredHitboxId = 0;
                }
                if (SelectedViews.Count == 0)
                {
                    EnsureStaticHook(false);
                }
            }
        }

        private static void EnsureStaticHook(bool subscribe)
        {
            if (subscribe == _staticEventsHooked)
            {
                return;
            }
            _staticEventsHooked = subscribe;
            if (subscribe)
            {
                ArtViewFactory.OnArtDressed += StaticHandleArtDressed;
                ArtViewFactory.OnArtUndressed += StaticHandleArtUndressed;
            }
            else
            {
                ArtViewFactory.OnArtDressed -= StaticHandleArtDressed;
                ArtViewFactory.OnArtUndressed -= StaticHandleArtUndressed;
            }
        }

        private static void StaticHandleArtDressed(GameObject hitbox, string kind, string contentId, ArtInstanceHandle handle)
        {
            if (hitbox == null)
            {
                return;
            }
            int id = hitbox.GetInstanceID();
            if (!SelectedViews.TryGetValue(id, out MachineView mv))
            {
                return;
            }
            if (mv == null)
            {
                SelectedViews.Remove(id);
                if (SelectedViews.Count == 0)
                {
                    EnsureStaticHook(false);
                }
                return;
            }
            if (mv._isSelected)
            {
                mv.ApplyFormalSelectionHighlight(true);
            }
        }

        private static void StaticHandleArtUndressed(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return;
            }
            int id = hitbox.GetInstanceID();
            if (!SelectedViews.TryGetValue(id, out MachineView mv))
            {
                return;
            }
            if (mv == null)
            {
                SelectedViews.Remove(id);
                if (SelectedViews.Count == 0)
                {
                    EnsureStaticHook(false);
                }
                return;
            }
            mv.ClearFormalVisuals(clearRingObject: false);
        }

        private void ApplyFormalSelectionHighlight(bool active)
        {
            if (!active)
            {
                ClearFormalVisuals(clearRingObject: false);
                return;
            }

            if (!ArtViewFactory.TryGetHandle(gameObject, out ArtInstanceHandle handle) || handle == null || !handle.HasActiveArt)
            {
                ClearFormalVisuals(clearRingObject: false);
                return;
            }

            MeshRenderer[] renderers = handle.GetComponentsInChildren<MeshRenderer>(true);
            if (renderers != null && renderers.Length > 0)
            {
                if (_sharedHighlightMpb == null)
                {
                    _sharedHighlightMpb = new MaterialPropertyBlock();
                }

                _sharedHighlightMpb.Clear();
                _sharedHighlightMpb.SetColor(BaseColorId, FormalSelectTint);
                _sharedHighlightMpb.SetColor(ColorId, FormalSelectTint);
                _sharedHighlightMpb.SetColor(EmissionColorId, FormalSelectEmission);

                for (int i = 0; i < renderers.Length; i++)
                {
                    MeshRenderer mr = renderers[i];
                    if (mr != null)
                    {
                        mr.SetPropertyBlock(_sharedHighlightMpb);
                    }
                }
            }

            float diameter = ComputeRingDiameter(handle, renderers);
            EnsureSelectionRing(diameter);
            if (_selectionRing != null)
            {
                _selectionRing.SetActive(true);
            }
            _artHighlighted = true;
        }

        private void ClearFormalVisuals(bool clearRingObject)
        {
            if (ArtViewFactory.TryGetHandle(gameObject, out ArtInstanceHandle handle) && handle != null)
            {
                MeshRenderer[] renderers = handle.GetComponentsInChildren<MeshRenderer>(true);
                if (renderers != null)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (renderers[i] != null)
                        {
                            renderers[i].SetPropertyBlock(null);
                        }
                    }
                }
            }

            if (_selectionRing != null)
            {
                if (clearRingObject)
                {
                    DestroyObjectSafe(_selectionRing);
                    _selectionRing = null;
                }
                else
                {
                    _selectionRing.SetActive(false);
                }
            }

            _artHighlighted = false;
        }

        private float ComputeRingDiameter(ArtInstanceHandle handle, MeshRenderer[] renderers)
        {
            float maxExtent = 0f;
            Vector3 center = transform.position;
            if (renderers != null)
            {
                for (int i = 0; i < renderers.Length; i++)
                {
                    MeshRenderer mr = renderers[i];
                    if (mr == null || !mr.enabled)
                    {
                        continue;
                    }
                    Bounds b = mr.bounds;
                    float dx = Mathf.Max(Mathf.Abs(b.max.x - center.x), Mathf.Abs(b.min.x - center.x));
                    float dz = Mathf.Max(Mathf.Abs(b.max.z - center.z), Mathf.Abs(b.min.z - center.z));
                    float r = Mathf.Max(dx, dz);
                    if (r > maxExtent)
                    {
                        maxExtent = r;
                    }
                }
            }

            float raw = maxExtent > 0.05f ? maxExtent * 2.25f : 2.2f;
            return Mathf.Clamp(raw, 1.6f, 4.8f);
        }

        private void EnsureSelectionRing(float diameter)
        {
            if (_selectionRing == null)
            {
                // 挂在 MachineView（ArtAnchor 的同级兄弟节点），严禁挂进 ArtAnchor 破坏子部件 localScale == (1,1,1) 约束
                _selectionRing = new GameObject(SelectionRingName);
                if (!Application.isPlaying)
                {
                    _selectionRing.hideFlags = HideFlags.DontSave;
                }
                _selectionRing.transform.SetParent(transform, false);

                MeshFilter mf = _selectionRing.AddComponent<MeshFilter>();
                mf.sharedMesh = EnsureRingMesh();

                MeshRenderer mr = _selectionRing.AddComponent<MeshRenderer>();
                mr.sharedMaterial = EnsureRingMaterial();
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }

            // UnitCapsule 中心 y=1，底面接地 y=-1.0；真球模式下父节点 m.View 已贴球（+1.0m 且对齐 sphereUp），直接用局部偏移避免二次缩距
            if (PlanetGroundSampler.IsRealSphereActive)
            {
                _selectionRing.transform.localPosition = new Vector3(0f, -0.94f, 0f);
                _selectionRing.transform.localRotation = Quaternion.identity;
            }
            else
            {
                Vector3 worldPos = BinGames.Sim.ViewOrigin.ToWorld(transform.position);
                if (PlanetGroundSampler.SampleHeightAndNormal(worldPos.x, worldPos.z, out float gy, out Vector3 normal))
                {
                    _selectionRing.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(worldPos.x, gy, worldPos.z) + normal * 0.06f);
                    _selectionRing.transform.rotation = Quaternion.FromToRotation(Vector3.up, normal);
                }
                else
                {
                    _selectionRing.transform.localPosition = new Vector3(0f, -0.96f, 0f);
                    _selectionRing.transform.localRotation = Quaternion.identity;
                }
            }
            _selectionRing.transform.localScale = new Vector3(diameter, 1f, diameter);
        }

        private void LateUpdate()
        {
            if (!_isSelected || _selectionRing == null || !_selectionRing.activeSelf || !PlanetGroundSampler.IsActiveForObserved())
            {
                return;
            }
            if (PlanetGroundSampler.IsRealSphereActive)
            {
                _selectionRing.transform.localPosition = new Vector3(0f, -0.94f, 0f);
                _selectionRing.transform.localRotation = Quaternion.identity;
                return;
            }
            Vector3 worldPos = BinGames.Sim.ViewOrigin.ToWorld(transform.position);
            if (PlanetGroundSampler.SampleHeightAndNormal(worldPos.x, worldPos.z, out float gy, out Vector3 normal))
            {
                _selectionRing.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(worldPos.x, gy, worldPos.z) + normal * 0.06f);
                _selectionRing.transform.rotation = Quaternion.FromToRotation(Vector3.up, normal);
            }
        }

        private static Mesh EnsureRingMesh()
        {
            if (_sharedRingMesh != null)
            {
                return _sharedRingMesh;
            }

            var mesh = new Mesh
            {
                name = "PL_MachineSelectionRingQuad",
                hideFlags = HideFlags.DontSave,
                vertices = new[]
                {
                    new Vector3(-0.5f, 0f, -0.5f),
                    new Vector3(-0.5f, 0f,  0.5f),
                    new Vector3( 0.5f, 0f,  0.5f),
                    new Vector3( 0.5f, 0f, -0.5f),
                },
                uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(1f, 0f),
                },
                normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up },
                triangles = new[] { 0, 1, 2, 0, 2, 3 },
            };
            mesh.RecalculateBounds();
            _sharedRingMesh = mesh;
            return _sharedRingMesh;
        }

        private static Texture2D EnsureRingTexture()
        {
            if (_sharedRingTex != null)
            {
                return _sharedRingTex;
            }

            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, false)
            {
                name = "PL_MachineSelectionRingTex",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
            };

            var px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float ny = ((y + 0.5f) / size) * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) / size) * 2f - 1f;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    // 主实线外环 + 柔和内晕，色盲安全高对比轮廓
                    float outerRing = Mathf.Clamp01(1f - Mathf.Abs(r - 0.86f) / 0.055f);
                    float innerTick = Mathf.Clamp01(1f - Mathf.Abs(r - 0.72f) / 0.025f) * 0.45f;
                    float angle = Mathf.Atan2(ny, nx);
                    float cardinal = Mathf.Clamp01(Mathf.Abs(Mathf.Cos(angle * 2f)) - 0.82f) / 0.18f;
                    float tick = innerTick * cardinal;
                    float a = Mathf.Clamp01(Mathf.Max(outerRing, tick));
                    // 极淡内部底盘增强浅沙地可见度
                    if (r < 0.83f)
                    {
                        a = Mathf.Max(a, 0.08f * (r / 0.83f));
                    }
                    px[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }

            tex.SetPixels(px);
            tex.Apply(false, true);
            _sharedRingTex = tex;
            return _sharedRingTex;
        }

        private static Material EnsureRingMaterial()
        {
            if (_sharedRingMat != null)
            {
                return _sharedRingMat;
            }

            Shader shader = PresentationMaterials.FindSoftParticleShader();
            var mat = new Material(shader)
            {
                name = "PL_MachineSelectionRingMat",
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                renderQueue = (int)RenderQueue.Transparent + 5,
            };
            Texture2D tex = EnsureRingTexture();
            if (mat.HasProperty(BaseMapId))
            {
                mat.SetTexture(BaseMapId, tex);
            }
            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, SelectionRingColor);
            }
            if (mat.HasProperty(ColorId))
            {
                mat.SetColor(ColorId, SelectionRingColor);
            }
            if (mat.HasProperty(SrcBlendId))
            {
                mat.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
            }
            if (mat.HasProperty(DstBlendId))
            {
                mat.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
            }

            _sharedRingMat = mat;
            return _sharedRingMat;
        }

        public static void ReleaseSharedSelectionResources()
        {
            DestroyObjectSafe(_sharedRingMat);
            DestroyObjectSafe(_sharedRingTex);
            DestroyObjectSafe(_sharedRingMesh);
            _sharedRingMat = null;
            _sharedRingTex = null;
            _sharedRingMesh = null;
        }

        private void OnDestroy()
        {
            HookArtEvents(false);
            ClearFormalVisuals(clearRingObject: true);
        }

        private static void DestroyObjectSafe(Object obj)
        {
            if (obj == null)
            {
                return;
            }
            if (Application.isPlaying)
            {
                Destroy(obj);
            }
            else
            {
                DestroyImmediate(obj);
            }
        }
    }
}
