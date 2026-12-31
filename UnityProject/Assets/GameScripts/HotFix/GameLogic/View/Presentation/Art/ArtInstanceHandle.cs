using System.Collections.Generic;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 挂在 ArtAnchor 上的资源引用句柄（PL-ART-01）。
    /// 负责在实体销毁/切区/Undress 时成对归还全部 IArtAssetSource 引用并注销诊断记录，杜绝句柄泄漏。
    /// 纯 C# 侧的 AssetLease 同时由 ArtViewFactory 托管，防止编辑模式 DestroyImmediate 未回调 OnDestroy 时漏释。
    /// </summary>
    [ExecuteAlways]
    public sealed class ArtInstanceHandle : MonoBehaviour
    {
        private IArtAssetSource _source;
        private readonly List<UnityEngine.Object> _trackedAssets = new List<UnityEngine.Object>(4);
        private readonly List<Renderer> _hiddenRenderers = new List<Renderer>(4);
        private readonly List<string> _sockets = new List<string>(8);
        private readonly Dictionary<MeshRenderer, Material[]> _originalSharedMaterials = new Dictionary<MeshRenderer, Material[]>();
        private Transform _hiddenSilhouette;
        private bool _released;

        public GameObject TargetHitbox { get; private set; }
        public int TargetInstanceId { get; private set; }
        public int EntityToken { get; private set; }
        public int WorldGeneration { get; private set; }
        public string ContentId { get; private set; }
        public string EffectiveContentId { get; private set; }
        public string AssetId { get; private set; }
        public ArtAnchorLayout Layout { get; private set; }
        public float EffectiveVisualScale { get; private set; } = 1f;
        public Vector3 AnchorLocalOffset { get; private set; }
        public string WeaponContentId { get; private set; }
        public string StructureContentId { get; private set; }
        public string UtilityContentId { get; private set; }
        public string LoadoutSignature { get; private set; }
        public bool HasActiveArt { get; private set; }
        public ArtPartIndex PartIndex { get; } = new ArtPartIndex();
        public IReadOnlyList<string> SocketNames => _sockets;
        public IReadOnlyDictionary<MeshRenderer, Material[]> OriginalSharedMaterials => _originalSharedMaterials;

        public void Initialize(
            GameObject targetHitbox,
            int entityToken,
            int worldGeneration,
            IArtAssetSource source,
            string contentId,
            string loadoutSignature)
        {
            TargetHitbox = targetHitbox;
            TargetInstanceId = targetHitbox != null ? targetHitbox.GetInstanceID() : 0;
            EntityToken = entityToken;
            WorldGeneration = worldGeneration;
            _source = source;
            ContentId = contentId ?? string.Empty;
            EffectiveContentId = ContentId;
            LoadoutSignature = loadoutSignature ?? string.Empty;
            EffectiveVisualScale = 1f;
            AnchorLocalOffset = Vector3.zero;
            _released = false;
            ArtViewFactory.RegisterLease(TargetInstanceId, this, source, _trackedAssets);
        }

        public void SetLayoutMetadata(
            ArtAnchorLayout layout,
            float effectiveVisualScale,
            Vector3 anchorLocalOffset,
            string effectiveContentId)
        {
            Layout = layout;
            EffectiveVisualScale = effectiveVisualScale > 0.01f ? effectiveVisualScale : 1f;
            AnchorLocalOffset = anchorLocalOffset;
            EffectiveContentId = effectiveContentId ?? string.Empty;
        }

        public void CaptureOriginalMaterials()
        {
            MeshRenderer[] renderers = GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer r = renderers[i];
                if (r == null || _originalSharedMaterials.ContainsKey(r))
                {
                    continue;
                }

                Material[] mats = r.sharedMaterials;
                if (mats == null)
                {
                    _originalSharedMaterials.Add(r, System.Array.Empty<Material>());
                }
                else
                {
                    var snapshot = new Material[mats.Length];
                    System.Array.Copy(mats, snapshot, mats.Length);
                    _originalSharedMaterials.Add(r, snapshot);
                }
            }
        }

        public void RestoreOriginalMaterials()
        {
            foreach (KeyValuePair<MeshRenderer, Material[]> kv in _originalSharedMaterials)
            {
                MeshRenderer r = kv.Key;
                if (r == null)
                {
                    continue;
                }

                Material[] snapshot = kv.Value;
                if (snapshot == null)
                {
                    r.sharedMaterials = System.Array.Empty<Material>();
                }
                else
                {
                    var copy = new Material[snapshot.Length];
                    System.Array.Copy(snapshot, copy, snapshot.Length);
                    r.sharedMaterials = copy;
                }
            }
        }

        public void SetLoadoutIds(string weaponContentId, string structureContentId, string utilityContentId)
        {
            WeaponContentId = weaponContentId ?? string.Empty;
            StructureContentId = structureContentId ?? string.Empty;
            UtilityContentId = utilityContentId ?? string.Empty;
        }

        public void TrackAsset(UnityEngine.Object asset)
        {
            if (asset != null)
            {
                _trackedAssets.Add(asset);
            }
        }

        public void RecordHiddenRenderer(Renderer renderer)
        {
            if (renderer != null && !_hiddenRenderers.Contains(renderer))
            {
                _hiddenRenderers.Add(renderer);
            }
        }

        public void RecordHiddenSilhouette(Transform silhouette)
        {
            _hiddenSilhouette = silhouette;
        }

        public void SetSockets(IEnumerable<string> socketNames)
        {
            _sockets.Clear();
            if (socketNames == null)
            {
                return;
            }

            foreach (string s in socketNames)
            {
                if (!string.IsNullOrEmpty(s))
                {
                    _sockets.Add(s);
                }
            }
        }

        public void MarkActive(string assetId)
        {
            AssetId = assetId ?? string.Empty;
            HasActiveArt = true;
        }

        public void RestoreFallbackVisuals()
        {
            if (_hiddenSilhouette != null)
            {
                _hiddenSilhouette.gameObject.SetActive(true);
                _hiddenSilhouette = null;
            }

            for (int i = 0; i < _hiddenRenderers.Count; i++)
            {
                Renderer r = _hiddenRenderers[i];
                if (r != null)
                {
                    r.enabled = true;
                }
            }

            _hiddenRenderers.Clear();
        }

        public void ReleaseAssets()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            HasActiveArt = false;

            if (_source != null)
            {
                for (int i = 0; i < _trackedAssets.Count; i++)
                {
                    UnityEngine.Object asset = _trackedAssets[i];
                    if (asset != null)
                    {
                        _source.Release(asset);
                    }
                }
            }

            _trackedAssets.Clear();
            PartIndex.Clear();
            _sockets.Clear();
            _originalSharedMaterials.Clear();
            ArtViewFactory.UnregisterHandle(this);
        }

        internal bool MarkReleasedFromFactory()
        {
            if (_released)
            {
                return false;
            }

            _released = true;
            HasActiveArt = false;
            _trackedAssets.Clear();
            PartIndex.Clear();
            _sockets.Clear();
            _originalSharedMaterials.Clear();
            return true;
        }

        private void OnDestroy()
        {
            ReleaseAssets();
        }
    }
}
