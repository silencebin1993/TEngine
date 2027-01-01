using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using Cysharp.Threading.Tasks;
using GameConfig.fg;
using GameLogic.Campaign.Grid;
using GameLogic.View.Presentation.Art;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.View.Presentation.Indicators
{
    /// <summary>
    /// 建造放置前 3D 半透明绿/红建筑虚影预览（复用 ArtViewFactory.ActiveSource 与 art_content_map 校准缩放/偏航，
    /// 位置、朝向、尺寸与正式落地建筑 100% 吻合；使用共享静态透明材质，零材质克隆泄漏；退出/切换/销毁时严格 Release）。
    /// 保留地面格与不合法红叉保证色盲安全可读。
    /// </summary>
    public sealed class BuildGhostArtPreview : IDisposable
    {
        private const string RootName = "BuildGhostArt3D";

        private static readonly Color LegalColor = new Color(0.20f, 0.90f, 0.42f, 0.36f);
        private static readonly Color IllegalColor = new Color(0.96f, 0.24f, 0.18f, 0.42f);

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");

        private static Material _legalSharedMat;
        private static Material _illegalSharedMat;
        private static readonly Dictionary<int, Material[]> LegalMatArrays = new Dictionary<int, Material[]>(4);
        private static readonly Dictionary<int, Material[]> IllegalMatArrays = new Dictionary<int, Material[]>(4);

        private GameObject _previewRoot;
        private GameObject _instance;
        private MeshRenderer[] _renderers;
        private int[] _slotCounts;
        private IArtAssetSource _loadedSource;
        private GameObject _loadedPrefab;
        private string _loadedTypeId;
        private string _loadedLocation;
        private string _pendingTypeId;
        private int _requestToken;
        private Vector2 _lastCenter;
        private int _lastFootprintW = 3;
        private int _lastFootprintH = 3;
        private int _lastRotDeg;
        private float _lastYaw;
        private bool _lastOk;
        private bool _hasAppliedValidity;
        private bool _appliedOk;
        private GameObject _skirtGo;

        public string ActiveTypeId => _loadedTypeId;
        public bool HasActiveInstance => _instance != null;
        public bool IsValidState => _lastOk;

        public void UpdatePreview(Transform parent, GridPlacementResult preview)
        {
            if (!PresentationArt.IsEnabled || parent == null || preview == null || string.IsNullOrEmpty(preview.TypeId))
            {
                Clear();
                return;
            }

            int fw = 3;
            int fh = 3;
            if (GridContent.TryGetBuilding(preview.TypeId, out BuildingGrid grid))
            {
                fw = grid.FootprintW;
                fh = grid.FootprintH;
            }

            _lastCenter = GridMath.FootprintCenter(preview.Pivot, fw, fh, preview.Rotation);
            _lastFootprintW = fw;
            _lastFootprintH = fh;
            _lastRotDeg = preview.Rotation;
            _lastYaw = GridMath.NormalizeRotation(preview.Rotation);
            _lastOk = preview.Ok;

            if (string.Equals(_loadedTypeId, preview.TypeId, StringComparison.Ordinal) && _previewRoot != null && _instance != null)
            {
                if (_previewRoot.transform.parent != parent)
                {
                    _previewRoot.transform.SetParent(parent, false);
                }
                ApplyTransform();
                ApplyValidityMaterial(_lastOk);
                return;
            }

            if (string.Equals(_pendingTypeId, preview.TypeId, StringComparison.Ordinal))
            {
                return;
            }

            Clear();
            int token = ++_requestToken;
            _pendingTypeId = preview.TypeId;
            LoadAndBuildAsync(parent, preview.TypeId, token).Forget();
        }

        public void Clear()
        {
            _requestToken++;
            _pendingTypeId = null;
            _loadedTypeId = null;
            _loadedLocation = null;
            _hasAppliedValidity = false;
            _renderers = null;
            _slotCounts = null;

            if (_previewRoot != null)
            {
                DestroyObjectSafe(_previewRoot);
                _previewRoot = null;
            }
            if (_skirtGo != null)
            {
                DestroyObjectSafe(_skirtGo);
                _skirtGo = null;
            }
            _instance = null;

            if (_loadedSource != null && _loadedPrefab != null)
            {
                _loadedSource.Release(_loadedPrefab);
            }
            _loadedSource = null;
            _loadedPrefab = null;
        }

        public void Dispose()
        {
            Clear();
        }

        public static void ReleaseSharedMaterials()
        {
            LegalMatArrays.Clear();
            IllegalMatArrays.Clear();
            DestroyObjectSafe(_legalSharedMat);
            DestroyObjectSafe(_illegalSharedMat);
            _legalSharedMat = null;
            _illegalSharedMat = null;
        }

        private async UniTaskVoid LoadAndBuildAsync(Transform parent, string typeId, int token)
        {
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            if (source == null)
            {
                if (token == _requestToken)
                {
                    _pendingTypeId = null;
                }
                return;
            }

            ArtContentMap map = await ArtViewFactory.EnsureContentMapAsync();
            if (IsStale(token, parent))
            {
                return;
            }

            if (map == null || !map.IsValid || !map.TryGet(typeId, out ArtContentMapEntry entry) || string.IsNullOrWhiteSpace(entry.catalogKey))
            {
                if (token == _requestToken)
                {
                    _pendingTypeId = null;
                }
                return;
            }

            string location = entry.catalogKey;
            GameObject prefab = null;
            try
            {
                prefab = await source.LoadPrefabAsync(location);
            }
            catch (Exception)
            {
                prefab = null;
            }

            if (IsStale(token, parent))
            {
                if (prefab != null)
                {
                    source.Release(prefab);
                }
                return;
            }

            if (prefab == null)
            {
                if (token == _requestToken)
                {
                    _pendingTypeId = null;
                }
                return;
            }

            float effectiveScale = entry.visualScale > 0.01f ? entry.visualScale : 1f;
            float yawOffsetDeg = entry.visualYawOffsetDeg;

            // 外层根节点承担世界定位、朝向与校准 visualScale；内部 Prefab 及其子部件严格保持 localScale == Vector3.one
            _previewRoot = new GameObject(RootName);
            if (!Application.isPlaying)
            {
                _previewRoot.hideFlags = HideFlags.DontSave;
            }
            _previewRoot.transform.SetParent(parent, false);
            _previewRoot.transform.localScale = Vector3.one * effectiveScale;

            _instance = UnityEngine.Object.Instantiate(prefab, _previewRoot.transform, false);
            _instance.name = location;
            _instance.transform.localPosition = Vector3.zero;
            _instance.transform.localRotation = Mathf.Abs(yawOffsetDeg) > 1e-2f
                ? Quaternion.Euler(0f, yawOffsetDeg, 0f) * ArtViewFactory.ModelForwardAlignment
                : ArtViewFactory.ModelForwardAlignment;
            _instance.transform.localScale = Vector3.one;

            StripColliders(_instance);

            _renderers = _instance.GetComponentsInChildren<MeshRenderer>(true);
            _slotCounts = new int[_renderers.Length];
            for (int i = 0; i < _renderers.Length; i++)
            {
                MeshRenderer mr = _renderers[i];
                if (mr == null)
                {
                    continue;
                }
                Material[] mats = mr.sharedMaterials;
                _slotCounts[i] = mats != null && mats.Length > 0 ? mats.Length : 1;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }

            _loadedSource = source;
            _loadedPrefab = prefab;
            _loadedTypeId = typeId;
            _loadedLocation = location;
            _pendingTypeId = null;
            _hasAppliedValidity = false;

            ApplyTransform();
            ApplyValidityMaterial(_lastOk);
        }

        private bool IsStale(int token, Transform parent)
        {
            return token != _requestToken || !PresentationArt.IsEnabled || parent == null;
        }

        private void ApplyTransform()
        {
            if (_previewRoot == null)
            {
                return;
            }

            // 与 HomeValleyController.PlaceBuildingTransform 精确一致：采样占地四角 + 中心高程并在斜坡显示基座裙边预览
            PlanetGroundSampler.SampleFootprintRange(
                _lastCenter, _lastFootprintW, _lastFootprintH, _lastRotDeg,
                out float minY, out float maxY, out float gy, out _);
            _previewRoot.transform.position = ViewOrigin.ToView(new Vector3(_lastCenter.x, gy, _lastCenter.y));
            _previewRoot.transform.rotation = Quaternion.Euler(0f, _lastYaw, 0f);
            UpdateSkirtPreview(gy, minY, maxY);
        }

        private void UpdateSkirtPreview(float centerGy, float minY, float maxY)
        {
            float drop = centerGy - minY;
            bool needSkirt = PlanetGroundSampler.IsActiveForObserved() && drop > 0.08f && _previewRoot != null && _previewRoot.transform.parent != null;
            if (!needSkirt)
            {
                if (_skirtGo != null) _skirtGo.SetActive(false);
                return;
            }
            if (_skirtGo == null)
            {
                _skirtGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
                _skirtGo.name = "BuildGhostFoundationSkirt";
                if (!Application.isPlaying) _skirtGo.hideFlags = HideFlags.DontSave;
                StripColliders(_skirtGo);
                _skirtGo.transform.SetParent(_previewRoot.transform.parent, false);
                MeshRenderer mr = _skirtGo.GetComponent<MeshRenderer>();
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
            // 使用未旋转原始宽高 + _lastYaw 旋转，避免 GridMath.RotatedSize 与 Quaternion.Euler 双重旋转 90°
            float skirtH = drop + 0.25f + Mathf.Min(0.12f, maxY - centerGy);
            float skirtCenterY = minY - 0.25f + skirtH * 0.5f;
            _skirtGo.transform.position = ViewOrigin.ToView(new Vector3(_lastCenter.x, skirtCenterY, _lastCenter.y));
            _skirtGo.transform.rotation = Quaternion.Euler(0f, _lastYaw, 0f);
            _skirtGo.transform.localScale = new Vector3(Mathf.Max(0.5f, _lastFootprintW - 0.1f), skirtH, Mathf.Max(0.5f, _lastFootprintH - 0.1f));
            _skirtGo.GetComponent<MeshRenderer>().sharedMaterial = EnsureSharedMaterial(_lastOk);
            _skirtGo.SetActive(true);
        }

        private void ApplyValidityMaterial(bool isLegal)
        {
            if (_renderers == null || (_hasAppliedValidity && _appliedOk == isLegal))
            {
                return;
            }

            _hasAppliedValidity = true;
            _appliedOk = isLegal;
            Material shared = EnsureSharedMaterial(isLegal);
            Dictionary<int, Material[]> cache = isLegal ? LegalMatArrays : IllegalMatArrays;

            for (int i = 0; i < _renderers.Length; i++)
            {
                MeshRenderer mr = _renderers[i];
                if (mr == null)
                {
                    continue;
                }
                int slots = _slotCounts != null && i < _slotCounts.Length ? _slotCounts[i] : 1;
                mr.sharedMaterials = GetMaterialArray(cache, shared, slots);
            }
        }

        private static Material EnsureSharedMaterial(bool isLegal)
        {
            if (isLegal && _legalSharedMat != null)
            {
                return _legalSharedMat;
            }
            if (!isLegal && _illegalSharedMat != null)
            {
                return _illegalSharedMat;
            }

            Shader shader = PresentationMaterials.FindSoftParticleShader();
            Color col = isLegal ? LegalColor : IllegalColor;
            var mat = new Material(shader)
            {
                name = isLegal ? "PL_BuildGhostPreviewLegal" : "PL_BuildGhostPreviewIllegal",
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                renderQueue = (int)RenderQueue.Transparent + 2,
            };
            if (mat.HasProperty(BaseMapId))
            {
                mat.SetTexture(BaseMapId, Texture2D.whiteTexture);
            }
            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, col);
            }
            if (mat.HasProperty(ColorId))
            {
                mat.SetColor(ColorId, col);
            }
            if (mat.HasProperty(SrcBlendId))
            {
                mat.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
            }
            if (mat.HasProperty(DstBlendId))
            {
                mat.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
            }

            if (isLegal)
            {
                _legalSharedMat = mat;
            }
            else
            {
                _illegalSharedMat = mat;
            }
            return mat;
        }

        private static Material[] GetMaterialArray(Dictionary<int, Material[]> cache, Material mat, int slotCount)
        {
            int count = Mathf.Max(1, slotCount);
            if (cache.TryGetValue(count, out Material[] cached) && cached != null && cached[0] == mat)
            {
                return cached;
            }

            var arr = new Material[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = mat;
            }
            cache[count] = arr;
            return arr;
        }

        private static void StripColliders(GameObject root)
        {
            Collider[] colliders = root.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                DestroyObjectSafe(colliders[i]);
            }
        }

        private static void DestroyObjectSafe(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return;
            }
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(obj);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(obj);
            }
        }
    }
}
