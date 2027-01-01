using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Blueprint;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.View.Presentation.Art
{
    public enum ArtAnchorLayout
    {
        BuildingCube,
        UnitCapsule,
        TurretHead,
        PropCylinder,
    }

    /// <summary>运行时正式美术装配工厂（PL-ART-01）：映射校验、接地反缩放、朝向对齐、多部件装配、异步取消防复活、诊断表。</summary>
    public static class ArtViewFactory
    {
        public const string AnchorName = "ArtAnchor";

        /// <summary>
        /// 实查验证：mch_player_tracked_base (j_track_r z=-0.56) 与 mch_player_wheeled_base (p_wheel_fl +x/+z, rr -x/-z)
        /// 导入 Unity 后功能端均朝 +X；现役 PlaceholderSilhouette / TurretViews 炮管均朝 +Z。
        /// 绕 Y 轴旋转 -90° 可精确将 +X 对齐至 +Z（+Z 左翼对齐至 -X，右手/左手关系完全保持）。
        /// </summary>
        public static readonly Quaternion ModelForwardAlignment = Quaternion.Euler(0f, -90f, 0f);

        private static readonly string[] ModuleSocketCandidates = { "skt_mod_top", "skt_mod_l", "skt_mod_r" };
        private static readonly string[] UtilitySocketCandidates = { "skt_func_l", "skt_func_r" };

        public sealed class DiagnosticRecord
        {
            public GameObject Target;
            public int TargetInstanceId;
            public string EntityName;
            public string Kind;
            public string ContentId;
            public string AssetId;
            public string Status;
            public string ReasonCode;
            public string Detail;
            public string[] Sockets;
            public int PartKeyCount;
            public int MeshFilterCount;
            public ArtPartIndex PartIndex;
        }

        private sealed class ManagedLease
        {
            public ArtInstanceHandle Handle;
            public IArtAssetSource Source;
            public List<UnityEngine.Object> Assets;
            public bool Released;
        }

        private sealed class PendingDressRequest
        {
            public GameObject Hitbox;
            public string Kind;
            public string ContentId;
            public ArtAnchorLayout Layout;
            public string WeaponContentId;
            public string StructureContentId;
            public string UtilityContentId;
            public string DirectBaseLocation;
            public float VisualScale;
            public float VisualYawDeg;
            public float AnchorYOffset;
            public int Attempts;
        }

        private const int MaxRetryAttempts = 3;

        private static readonly Dictionary<int, DiagnosticRecord> RecordsById = new Dictionary<int, DiagnosticRecord>();
        private static readonly List<DiagnosticRecord> RecordList = new List<DiagnosticRecord>();
        private static readonly Dictionary<int, int> EntityTokens = new Dictionary<int, int>();
        private static readonly Dictionary<int, ArtInstanceHandle> ActiveHandles = new Dictionary<int, ArtInstanceHandle>();
        private static readonly Dictionary<int, ManagedLease> ManagedLeases = new Dictionary<int, ManagedLease>();
        private static readonly Dictionary<int, PendingDressRequest> PendingRetries = new Dictionary<int, PendingDressRequest>();
        private static readonly List<int> ScratchRetryKeys = new List<int>(16);
        private static readonly List<PendingDressRequest> ScratchRetryBatch = new List<PendingDressRequest>(16);

        private static IArtAssetSource _activeSource;
        private static IArtAssetSource _defaultSource;
        private static ArtContentMap _contentMap;
        private static bool _contentMapLoaded;
        private static int _worldGeneration = 1;
        private static int _nextToken = 1;
        private static Material _buildSiteMaterial;
        private static Texture2D _buildSiteTex;
        private static readonly Dictionary<long, Mesh> BuildSiteMeshCache = new Dictionary<long, Mesh>(4);
        private static Dictionary<string, Vector3> _mountMuzzleLocalPos;
        private static bool _mountDataLoadAttempted;

        [Serializable]
        private sealed class MountSocketPose
        {
            public string name;
            public Vector3 localPos;
        }

        [Serializable]
        private sealed class MountPoseEntry
        {
            public string assetId;
            public MountSocketPose[] socketPoses;
        }

        [Serializable]
        private sealed class MountPoseFile
        {
            public int version;
            public MountPoseEntry[] entries;
        }

        public static int WorldGeneration => _worldGeneration;
        public static ArtContentMap ContentMap => _contentMap;
        public static IReadOnlyList<DiagnosticRecord> Records => RecordList;
        public static int PendingRetryCount => PendingRetries.Count;

        /// <summary>只读零分配统计当前存活实体的三维正式美术装配进度（供加载进度条与自检读取）。</summary>
        public static void GetDressProgress(out int total, out int active, out int pending, out int fallback)
        {
            total = 0;
            active = 0;
            pending = 0;
            fallback = 0;
            for (int i = 0; i < RecordList.Count; i++)
            {
                DiagnosticRecord rec = RecordList[i];
                if (rec == null || rec.Target == null)
                {
                    continue;
                }
                total++;
                if (string.Equals(rec.Status, "Active", StringComparison.Ordinal))
                {
                    active++;
                }
                else if (string.Equals(rec.Status, "Pending", StringComparison.Ordinal))
                {
                    pending++;
                }
                else
                {
                    fallback++;
                }
            }
        }

        /// <summary>正式美术装配完成后通知运行期表现驱动桥接（建筑动效、炮塔骨骼、载具行走机构与贴地悬挂）。</summary>
        public static event Action<GameObject, string, string, ArtInstanceHandle> OnArtDressed;

        /// <summary>正式美术卸除前通知运行期表现驱动桥接成对注销，杜绝悬空引用或残留变换。</summary>
        public static event Action<GameObject> OnArtUndressed;

        public static IArtAssetSource ActiveSource
        {
            get
            {
                if (_activeSource == null)
                {
                    _defaultSource ??= new YooArtAssetSource();
                    _activeSource = _defaultSource;
                }

                return _activeSource;
            }
        }

        public static void SetAssetSource(IArtAssetSource source)
        {
            _activeSource = source;
            _contentMap = null;
            _contentMapLoaded = false;
        }

        public static void SetContentMap(ArtContentMap map)
        {
            _contentMap = map;
            _contentMapLoaded = true;
        }

        public static void ResetOverrides()
        {
            _activeSource = _defaultSource;
            _contentMap = null;
            _contentMapLoaded = false;
            _mountMuzzleLocalPos = null;
            _mountDataLoadAttempted = false;
        }

        public static void SetMountDataJson(string json)
        {
            _mountDataLoadAttempted = true;
            _mountMuzzleLocalPos = ParseMuzzleLocalPositions(json);
        }

        public static async UniTask EnsureMountDataAsync()
        {
            if (_mountDataLoadAttempted && _mountMuzzleLocalPos != null)
            {
                return;
            }

            _mountDataLoadAttempted = true;
            try
            {
                TextAsset asset = await ActiveSource.LoadTextAsync("art_mount_data");
                if (asset != null)
                {
                    string json = asset.text;
                    ActiveSource.Release(asset);
                    _mountMuzzleLocalPos = ParseMuzzleLocalPositions(json);
                }
            }
            catch (Exception)
            {
                // 可选挂点表缺失时静默降级为无回退
            }
        }

        public static void BumpWorldGeneration()
        {
            _worldGeneration++;
            EntityTokens.Clear();
        }

        public static void ClearPendingRetries()
        {
            PendingRetries.Clear();
        }

        /// <summary>
        /// 幂等补装：对因暂态加载失败或异步世代中断而未能挂上真模、但目标 GameObject 仍存活的实体重试装配（单实体上限 3 次）。
        /// 无待重试项时立即零分配返回。
        /// </summary>
        public static int ReconcileUndressed()
        {
            if (PendingRetries.Count == 0 || !PresentationArt.IsEnabled)
            {
                return 0;
            }

            ScratchRetryKeys.Clear();
            ScratchRetryBatch.Clear();
            foreach (KeyValuePair<int, PendingDressRequest> kv in PendingRetries)
            {
                PendingDressRequest req = kv.Value;
                if (req == null || req.Hitbox == null || HasActiveVisual(req.Hitbox) || req.Attempts >= MaxRetryAttempts)
                {
                    ScratchRetryKeys.Add(kv.Key);
                    continue;
                }

                ScratchRetryKeys.Add(kv.Key);
                ScratchRetryBatch.Add(req);
            }

            for (int i = 0; i < ScratchRetryKeys.Count; i++)
            {
                PendingRetries.Remove(ScratchRetryKeys[i]);
            }
            ScratchRetryKeys.Clear();

            int dispatched = 0;
            for (int i = 0; i < ScratchRetryBatch.Count; i++)
            {
                PendingDressRequest req = ScratchRetryBatch[i];
                if (req.Hitbox == null)
                {
                    continue;
                }

                int nextAttempt = req.Attempts + 1;
                dispatched++;
                DressInternalAsync(
                    req.Hitbox,
                    req.Kind,
                    req.ContentId,
                    req.Layout,
                    req.WeaponContentId,
                    req.StructureContentId,
                    req.UtilityContentId,
                    req.DirectBaseLocation,
                    req.VisualScale,
                    req.VisualYawDeg,
                    req.AnchorYOffset,
                    nextAttempt).Forget();
            }

            ScratchRetryBatch.Clear();
            return dispatched;
        }

        private static void EnqueueRetry(
            GameObject hitbox,
            int targetId,
            string kind,
            string contentId,
            ArtAnchorLayout layout,
            string weaponContentId,
            string structureContentId,
            string utilityContentId,
            string directBaseLocation,
            float visualScale,
            float visualYawDeg,
            float anchorYOffset,
            int attempt)
        {
            if (hitbox == null || attempt >= MaxRetryAttempts)
            {
                return;
            }

            PendingRetries[targetId] = new PendingDressRequest
            {
                Hitbox = hitbox,
                Kind = kind,
                ContentId = contentId,
                Layout = layout,
                WeaponContentId = weaponContentId,
                StructureContentId = structureContentId,
                UtilityContentId = utilityContentId,
                DirectBaseLocation = directBaseLocation,
                VisualScale = visualScale,
                VisualYawDeg = visualYawDeg,
                AnchorYOffset = anchorYOffset,
                Attempts = attempt,
            };
        }

        public static async UniTask<ArtContentMap> EnsureContentMapAsync()
        {
            if (_contentMapLoaded && _contentMap != null)
            {
                return _contentMap;
            }

            IArtAssetSource source = ActiveSource;
            int generationAtStart = _worldGeneration;
            TextAsset asset = null;
            try
            {
                asset = await source.LoadTextAsync(ArtContentMap.Location);
            }
            catch (Exception ex)
            {
                _contentMap = ArtContentMap.Missing($"Failed to load art_content_map: {ex.Message}");
                _contentMapLoaded = true;
                return _contentMap;
            }

            if (asset == null)
            {
                _contentMap = ArtContentMap.Missing($"Asset not found: {ArtContentMap.Location}");
                _contentMapLoaded = true;
                return _contentMap;
            }

            string json = asset.text;
            source.Release(asset);

            if (generationAtStart != _worldGeneration)
            {
                // 切区过程中不覆盖新世代已注入的表
                return _contentMap ?? ArtContentMap.Missing("world generation changed during load");
            }

            _contentMap = ArtContentMap.LoadFromJson(json, out _, out _);
            _contentMapLoaded = true;
            return _contentMap;
        }

        public static bool HasActiveVisual(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return false;
            }

            int id = hitbox.GetInstanceID();
            return ActiveHandles.TryGetValue(id, out ArtInstanceHandle handle) && handle != null && handle.HasActiveArt;
        }

        public static bool HasAnyRecord(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return false;
            }

            int id = hitbox.GetInstanceID();
            return ActiveHandles.ContainsKey(id) || ManagedLeases.ContainsKey(id) || RecordsById.ContainsKey(id);
        }

        public static bool TryGetHandle(GameObject hitbox, out ArtInstanceHandle handle)
        {
            if (hitbox == null)
            {
                handle = null;
                return false;
            }

            return ActiveHandles.TryGetValue(hitbox.GetInstanceID(), out handle) && handle != null;
        }

        public static bool TryGetRecord(GameObject hitbox, out DiagnosticRecord record)
        {
            if (hitbox == null)
            {
                record = null;
                return false;
            }

            return RecordsById.TryGetValue(hitbox.GetInstanceID(), out record);
        }

        internal static void RegisterLease(int targetId, ArtInstanceHandle handle, IArtAssetSource source, List<UnityEngine.Object> trackedAssets)
        {
            if (targetId == 0 || handle == null)
            {
                return;
            }

            ReleaseManagedLease(targetId);
            ManagedLeases[targetId] = new ManagedLease
            {
                Handle = handle,
                Source = source,
                Assets = trackedAssets,
                Released = false,
            };
        }

        private static void ReleaseManagedLease(int targetId)
        {
            if (!ManagedLeases.TryGetValue(targetId, out ManagedLease lease))
            {
                return;
            }

            ManagedLeases.Remove(targetId);
            if (lease == null || lease.Released)
            {
                return;
            }

            lease.Released = true;
            if (lease.Source != null && lease.Assets != null)
            {
                for (int i = 0; i < lease.Assets.Count; i++)
                {
                    UnityEngine.Object asset = lease.Assets[i];
                    if (asset != null)
                    {
                        lease.Source.Release(asset);
                    }
                }
            }

            lease.Assets?.Clear();
            if (lease.Handle != null)
            {
                lease.Handle.MarkReleasedFromFactory();
            }
        }

        internal static void UnregisterHandle(ArtInstanceHandle handle)
        {
            if (handle == null)
            {
                return;
            }

            int id = handle.TargetInstanceId;
            if (id != 0 && ManagedLeases.TryGetValue(id, out ManagedLease lease) && ReferenceEquals(lease.Handle, handle))
            {
                lease.Released = true;
                ManagedLeases.Remove(id);
            }

            if (id != 0 && ActiveHandles.TryGetValue(id, out ArtInstanceHandle current) && ReferenceEquals(current, handle))
            {
                ActiveHandles.Remove(id);
            }
        }

        public static void ClearDiagnostics()
        {
            RecordsById.Clear();
            RecordList.Clear();
        }

        public static void ClearAll()
        {
            BumpWorldGeneration();

            var handleSnapshot = new List<ArtInstanceHandle>(ActiveHandles.Values);
            ActiveHandles.Clear();

            var leaseIds = new List<int>(ManagedLeases.Keys);
            var toDestroy = new List<GameObject>(handleSnapshot.Count);

            for (int i = 0; i < handleSnapshot.Count; i++)
            {
                ArtInstanceHandle h = handleSnapshot[i];
                if (h != null)
                {
                    if (h.TargetHitbox != null)
                    {
                        OnArtUndressed?.Invoke(h.TargetHitbox);
                    }
                    h.RestoreFallbackVisuals();
                    h.ReleaseAssets();
                    toDestroy.Add(h.gameObject);
                }
            }

            // 兜底回收：若外部在编辑模式 DestroyImmediate 了部分对象而未回调 OnDestroy，纯 C# 托管租约仍保证全部归零。
            for (int i = 0; i < leaseIds.Count; i++)
            {
                ReleaseManagedLease(leaseIds[i]);
            }

            for (int i = 0; i < toDestroy.Count; i++)
            {
                DestroyObject(toDestroy[i]);
            }

            ClearDiagnostics();
            EntityTokens.Clear();
            PendingRetries.Clear();
            ReleaseBuildSiteSharedResources();
        }

        public static void ResolveMachineLoadout(
            MachineRecord machine,
            out string weaponContentId,
            out string structureContentId,
            out string utilityContentId)
        {
            weaponContentId = null;
            structureContentId = null;
            utilityContentId = null;
            if (machine == null || string.IsNullOrEmpty(machine.BlueprintId))
            {
                return;
            }

            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }

            BlueprintRecord bp = BlueprintEditorService.Find(state, machine.BlueprintId);
            if (bp?.Versions == null || bp.Versions.Length == 0)
            {
                return;
            }

            BlueprintVersionRecord ver = null;
            for (int i = 0; i < bp.Versions.Length; i++)
            {
                BlueprintVersionRecord v = bp.Versions[i];
                if (v != null && v.Version == machine.BlueprintVersion)
                {
                    ver = v;
                    break;
                }
            }

            ver ??= BlueprintEditorService.FindActiveVersion(state, machine.BlueprintId);
            if (ver == null)
            {
                return;
            }

            weaponContentId = ver.PrimaryId;
            structureContentId = ver.StructureId;
            utilityContentId = ver.UtilityId;
        }

        public static void Undress(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return;
            }

            OnArtUndressed?.Invoke(hitbox);
            int id = hitbox.GetInstanceID();
            EntityTokens[id] = _nextToken++;
            PendingRetries.Remove(id);

            if (ActiveHandles.TryGetValue(id, out ArtInstanceHandle handle))
            {
                ActiveHandles.Remove(id);
                if (handle != null)
                {
                    handle.RestoreFallbackVisuals();
                    handle.ReleaseAssets();
                    DestroyObject(handle.gameObject);
                }
                else
                {
                    // handle 已被外部 DestroyImmediate 销毁且可能未回调 OnDestroy：由纯 C# 托管租约兜底释放。
                    ReleaseManagedLease(id);
                }
            }
            else
            {
                ReleaseManagedLease(id);
                Transform existing = hitbox.transform.Find(AnchorName);
                if (existing != null)
                {
                    ArtInstanceHandle orphan = existing.GetComponent<ArtInstanceHandle>();
                    if (orphan != null)
                    {
                        orphan.RestoreFallbackVisuals();
                        orphan.ReleaseAssets();
                    }

                    DestroyObject(existing.gameObject);
                }
            }

            RemoveDiagnostic(id);
        }

        public static UniTask<ArtInstanceHandle> DressAsync(
            GameObject hitbox,
            string kind,
            string contentId,
            ArtAnchorLayout layout,
            string weaponContentId = null,
            string structureContentId = null,
            string utilityContentId = null,
            string directBaseLocation = null,
            float visualScale = 1f,
            float visualYawDeg = 0f,
            float anchorYOffset = 0f)
        {
            return DressInternalAsync(
                hitbox,
                kind,
                contentId,
                layout,
                weaponContentId,
                structureContentId,
                utilityContentId,
                directBaseLocation,
                visualScale,
                visualYawDeg,
                anchorYOffset,
                attempt: 0);
        }

        private static async UniTask<ArtInstanceHandle> DressInternalAsync(
            GameObject hitbox,
            string kind,
            string contentId,
            ArtAnchorLayout layout,
            string weaponContentId,
            string structureContentId,
            string utilityContentId,
            string directBaseLocation,
            float visualScale,
            float visualYawDeg,
            float anchorYOffset,
            int attempt)
        {
            if (hitbox == null)
            {
                return null;
            }

            int targetId = hitbox.GetInstanceID();
            PendingRetries.Remove(targetId);
            string scaleTag = Mathf.Abs(visualScale - 1f) > 1e-3f ? $"|s{visualScale:F2}" : string.Empty;
            string yawTag = Mathf.Abs(visualYawDeg) > 1e-2f ? $"|y{visualYawDeg:F1}" : string.Empty;
            string yOffTag = Mathf.Abs(anchorYOffset) > 1e-3f ? $"|yo{anchorYOffset:F3}" : string.Empty;
            string loadoutSig = $"{contentId}|{weaponContentId}|{structureContentId}|{utilityContentId}|{directBaseLocation}{scaleTag}{yawTag}{yOffTag}";

            // 若当前实体已完成相同装配，不重复重建。
            if (ActiveHandles.TryGetValue(targetId, out ArtInstanceHandle existingHandle)
                && existingHandle != null
                && existingHandle.HasActiveArt
                && string.Equals(existingHandle.LoadoutSignature, loadoutSig, StringComparison.Ordinal))
            {
                PendingRetries.Remove(targetId);
                return existingHandle;
            }

            // 清理旧锚点与旧引用（保持引用计数成对）
            Undress(hitbox);

            int token = _nextToken++;
            EntityTokens[targetId] = token;
            int generation = _worldGeneration;
            IArtAssetSource source = ActiveSource;

            UpsertDiagnostic(new DiagnosticRecord
            {
                Target = hitbox,
                TargetInstanceId = targetId,
                EntityName = hitbox.name,
                Kind = kind ?? string.Empty,
                ContentId = contentId ?? string.Empty,
                AssetId = string.Empty,
                Status = "Pending",
                ReasonCode = ArtResolveReason.None,
                Detail = string.Empty,
                Sockets = Array.Empty<string>(),
                PartKeyCount = 0,
                MeshFilterCount = 0,
                PartIndex = null,
            });

            ArtContentMap map = await EnsureContentMapAsync();
            if (IsStale(hitbox, targetId, token, generation))
            {
                // 保持 BumpWorldGeneration 的硬中止契约（异步途中不复活、零残留）；
                // 仅当目标仍存活且因世代切换被截断时登记待补装队列，交由后续心跳幂等自愈。
                if (hitbox != null && generation != _worldGeneration)
                {
                    EnqueueRetry(hitbox, targetId, kind, contentId, layout, weaponContentId, structureContentId,
                        utilityContentId, directBaseLocation, visualScale, visualYawDeg, anchorYOffset, attempt);
                }
                return null;
            }

            if (map == null || !map.IsValid)
            {
                string reason = map == null ? ArtResolveReason.MapMissing : map.ErrorReason;
                string detail = map == null ? "art_content_map is null" : map.ErrorDetail;
                SetFallbackDiagnostic(hitbox, targetId, kind, contentId, reason, detail);
                if (reason == ArtResolveReason.MapMissing)
                {
                    EnqueueRetry(hitbox, targetId, kind, contentId, layout, weaponContentId, structureContentId,
                        utilityContentId, directBaseLocation, visualScale, visualYawDeg, anchorYOffset, attempt);
                }
                return null;
            }

            string baseLocation;
            if (!string.IsNullOrEmpty(directBaseLocation))
            {
                baseLocation = directBaseLocation;
            }
            else if (!map.TryResolveCatalogKey(contentId, out baseLocation, out string resolveReason))
            {
                SetFallbackDiagnostic(hitbox, targetId, kind, contentId, resolveReason, $"contentId not bound in art_content_map: {contentId}");
                return null;
            }

            GameObject basePrefab = null;
            try
            {
                basePrefab = await source.LoadPrefabAsync(baseLocation);
            }
            catch (Exception ex)
            {
                basePrefab = null;
                if (IsStale(hitbox, targetId, token, generation))
                {
                    if (hitbox != null && generation != _worldGeneration)
                    {
                        EnqueueRetry(hitbox, targetId, kind, contentId, layout, weaponContentId, structureContentId,
                            utilityContentId, directBaseLocation, visualScale, visualYawDeg, anchorYOffset, attempt);
                    }
                    return null;
                }

                SetFallbackDiagnostic(hitbox, targetId, kind, contentId, ArtResolveReason.AssetNotFound, $"load exception ({baseLocation}): {ex.Message}");
                EnqueueRetry(hitbox, targetId, kind, contentId, layout, weaponContentId, structureContentId,
                    utilityContentId, directBaseLocation, visualScale, visualYawDeg, anchorYOffset, attempt);
                return null;
            }

            if (IsStale(hitbox, targetId, token, generation))
            {
                if (basePrefab != null)
                {
                    source.Release(basePrefab);
                }

                if (hitbox != null && generation != _worldGeneration)
                {
                    EnqueueRetry(hitbox, targetId, kind, contentId, layout, weaponContentId, structureContentId,
                        utilityContentId, directBaseLocation, visualScale, visualYawDeg, anchorYOffset, attempt);
                }

                return null;
            }

            if (basePrefab == null)
            {
                SetFallbackDiagnostic(hitbox, targetId, kind, contentId, ArtResolveReason.AssetNotFound, $"prefab not found: {baseLocation}");
                EnqueueRetry(hitbox, targetId, kind, contentId, layout, weaponContentId, structureContentId,
                    utilityContentId, directBaseLocation, visualScale, visualYawDeg, anchorYOffset, attempt);
                return null;
            }

            if (!ArtMeshParts.TryGetParts(baseLocation, basePrefab, out ArtMeshParts meshParts, out string bpError))
            {
                source.Release(basePrefab);
                SetFallbackDiagnostic(hitbox, targetId, kind, contentId, ArtResolveReason.AssetNotFound, bpError);
                return null;
            }

            // 解析 art_content_map.json 可选尺寸/朝向校准（调用方未指定非默认 visualScale 时自动采用表值）
            float effectiveVisualScale = visualScale > 0.01f ? visualScale : 1f;
            float effectiveYawDeg = visualYawDeg;
            if (map.TryGet(contentId, out ArtContentMapEntry mapEntry) && mapEntry != null)
            {
                if (Mathf.Approximately(visualScale, 1f) && mapEntry.visualScale > 0.01f)
                {
                    effectiveVisualScale = mapEntry.visualScale;
                }

                effectiveYawDeg += mapEntry.visualYawOffsetDeg;
            }

            // 建立 ArtAnchor（建筑反缩放 + 接地；单位/炮塔 1:1 接地；环境道具支持可选均匀视觉比例）
            var anchorGo = new GameObject(AnchorName);
            Transform anchor = anchorGo.transform;
            anchor.SetParent(hitbox.transform, false);
            Vector3 anchorOffset = layout == ArtAnchorLayout.TurretHead
                ? new Vector3(0f, anchorYOffset, 0f)
                : Vector3.zero;
            ApplyAnchorLayout(anchor, hitbox.transform, layout, effectiveVisualScale, anchorOffset);

            var handle = anchorGo.AddComponent<ArtInstanceHandle>();
            handle.Initialize(hitbox, token, generation, source, contentId, loadoutSig);
            handle.SetLayoutMetadata(layout, effectiveVisualScale, anchorOffset, contentId);
            handle.SetLoadoutIds(weaponContentId, structureContentId, utilityContentId);
            handle.TrackAsset(basePrefab);
            ActiveHandles[targetId] = handle;

            // 隐藏原命中盒自身 MeshRenderer 与占位剪影（保留所有 Collider）
            HidePlaceholders(hitbox, layout, handle);

            // 实例化主体 Prefab：在 ArtAnchor 下严格保持 localScale=(1,1,1)，并通过 ModelForwardAlignment 对齐 +X -> +Z（可选叠加表现偏航）
            GameObject baseInstance = UnityEngine.Object.Instantiate(basePrefab, anchor, false);
            baseInstance.name = baseLocation;
            baseInstance.transform.localPosition = Vector3.zero;
            baseInstance.transform.localRotation = Mathf.Abs(effectiveYawDeg) > 1e-2f
                ? Quaternion.Euler(0f, effectiveYawDeg, 0f) * ModelForwardAlignment
                : ModelForwardAlignment;
            baseInstance.transform.localScale = Vector3.one;
            StripColliders(baseInstance);

            int meshFilterCount = meshParts.Count;
            handle.PartIndex.IndexHierarchy(ArtPartIndex.RootSocketId, baseLocation, baseInstance.transform);

            var sockets = CollectSockets(baseInstance.transform);
            handle.SetSockets(sockets.Keys);

            // 装配作战组件到 skt_weapon
            bool weaponMounted = false;
            if (!string.IsNullOrEmpty(weaponContentId) && sockets.TryGetValue(ArtPartIndex.WeaponSocketId, out Transform weaponSocket))
            {
                var (mounted, subMf) = await TryMountSubPartAsync(
                    hitbox, targetId, token, generation, source, map, handle,
                    ArtPartIndex.WeaponSocketId, weaponSocket, weaponContentId);
                if (IsStale(hitbox, targetId, token, generation))
                {
                    CleanupStaleAnchor(anchorGo, handle);
                    return null;
                }

                weaponMounted = mounted;
                meshFilterCount += subMf;
            }

            // 依 skt_weapon 是否装上控制顶部填充盖板显隐
            ApplyTopFillerVisibility(baseInstance.transform, !weaponMounted);

            // 装配结构模块到 skt_mod_*
            if (!string.IsNullOrEmpty(structureContentId) && TryFindFirstSocket(sockets, ModuleSocketCandidates, out string modSocketName, out Transform modSocket))
            {
                var (_, subMf) = await TryMountSubPartAsync(
                    hitbox, targetId, token, generation, source, map, handle,
                    modSocketName, modSocket, structureContentId);
                if (IsStale(hitbox, targetId, token, generation))
                {
                    CleanupStaleAnchor(anchorGo, handle);
                    return null;
                }

                meshFilterCount += subMf;
            }

            // 装配功能模块到 skt_func_*
            if (!string.IsNullOrEmpty(utilityContentId) && TryFindFirstSocket(sockets, UtilitySocketCandidates, out string funcSocketName, out Transform funcSocket))
            {
                var (_, subMf) = await TryMountSubPartAsync(
                    hitbox, targetId, token, generation, source, map, handle,
                    funcSocketName, funcSocket, utilityContentId);
                if (IsStale(hitbox, targetId, token, generation))
                {
                    CleanupStaleAnchor(anchorGo, handle);
                    return null;
                }

                meshFilterCount += subMf;
            }

            handle.CaptureOriginalMaterials();
            handle.MarkActive(baseLocation);
            PendingRetries.Remove(targetId);

            var socketArray = new string[handle.SocketNames.Count];
            for (int i = 0; i < handle.SocketNames.Count; i++)
            {
                socketArray[i] = handle.SocketNames[i];
            }

            UpsertDiagnostic(new DiagnosticRecord
            {
                Target = hitbox,
                TargetInstanceId = targetId,
                EntityName = hitbox.name,
                Kind = kind ?? string.Empty,
                ContentId = contentId ?? string.Empty,
                AssetId = baseLocation,
                Status = "Active",
                ReasonCode = ArtResolveReason.None,
                Detail = string.Empty,
                Sockets = socketArray,
                PartKeyCount = handle.PartIndex.Count,
                MeshFilterCount = meshFilterCount,
                PartIndex = handle.PartIndex,
            });

            OnArtDressed?.Invoke(hitbox, kind ?? string.Empty, contentId ?? string.Empty, handle);

            return handle;
        }

        private static async UniTask<(bool mounted, int meshFilterCount)> TryMountSubPartAsync(
            GameObject hitbox,
            int targetId,
            int token,
            int generation,
            IArtAssetSource source,
            ArtContentMap map,
            ArtInstanceHandle handle,
            string socketName,
            Transform socketTransform,
            string partContentId)
        {
            if (socketTransform == null || string.IsNullOrEmpty(partContentId))
            {
                return (false, 0);
            }

            if (!map.TryResolveCatalogKey(partContentId, out string partLocation, out _))
            {
                return (false, 0);
            }

            GameObject partPrefab = null;
            try
            {
                partPrefab = await source.LoadPrefabAsync(partLocation);
            }
            catch (Exception)
            {
                partPrefab = null;
            }

            if (IsStale(hitbox, targetId, token, generation))
            {
                if (partPrefab != null)
                {
                    source.Release(partPrefab);
                }

                return (false, 0);
            }

            if (partPrefab == null)
            {
                return (false, 0);
            }

            if (!ArtMeshParts.TryGetParts(partLocation, partPrefab, out ArtMeshParts partMeshParts, out _))
            {
                source.Release(partPrefab);
                return (false, 0);
            }

            handle.TrackAsset(partPrefab);
            GameObject partInstance = UnityEngine.Object.Instantiate(partPrefab, socketTransform, false);
            partInstance.name = partLocation;
            partInstance.transform.localPosition = Vector3.zero;
            partInstance.transform.localRotation = Quaternion.identity;
            partInstance.transform.localScale = Vector3.one;
            StripColliders(partInstance);

            handle.PartIndex.IndexHierarchy(socketName, partLocation, partInstance.transform);
            return (true, partMeshParts.Count);
        }

        private static void CleanupStaleAnchor(GameObject anchorGo, ArtInstanceHandle handle)
        {
            if (handle != null)
            {
                handle.RestoreFallbackVisuals();
                handle.ReleaseAssets();
            }

            if (anchorGo != null)
            {
                DestroyObject(anchorGo);
            }
        }

        private static bool IsStale(GameObject hitbox, int targetId, int token, int generation)
        {
            if (hitbox == null || generation != _worldGeneration)
            {
                return true;
            }

            return !EntityTokens.TryGetValue(targetId, out int currentToken) || currentToken != token;
        }

        /// <summary>
        /// 为推荐建造位（BuildSite_*）装配商业级贴地直角工业工程规划地标，隐藏原本的实心亮蓝占位方块，
        /// 保留原 BoxCollider 供点击发起建造；开关关或 Undress 时原样恢复占位渲染器。
        /// </summary>
        public static ArtInstanceHandle DressBuildSiteVisual(GameObject hitbox, float width, float depth)
        {
            if (hitbox == null)
            {
                return null;
            }

            int targetId = hitbox.GetInstanceID();
            float safeW = Mathf.Max(0.5f, width);
            float safeD = Mathf.Max(0.5f, depth);
            string loadoutSig = $"__build_site__|{safeW:F2}x{safeD:F2}";

            if (ActiveHandles.TryGetValue(targetId, out ArtInstanceHandle existing)
                && existing != null
                && existing.HasActiveArt
                && string.Equals(existing.LoadoutSignature, loadoutSig, StringComparison.Ordinal))
            {
                return existing;
            }

            Undress(hitbox);
            int token = _nextToken++;
            EntityTokens[targetId] = token;

            var anchorGo = new GameObject(AnchorName);
            if (!Application.isPlaying)
            {
                anchorGo.hideFlags = HideFlags.DontSave;
            }
            Transform anchor = anchorGo.transform;
            anchor.SetParent(hitbox.transform, false);
            ApplyAnchorLayout(anchor, hitbox.transform, ArtAnchorLayout.BuildingCube, 1f);

            var handle = anchorGo.AddComponent<ArtInstanceHandle>();
            handle.Initialize(hitbox, token, _worldGeneration, null, "env_build_site", loadoutSig);
            handle.SetLayoutMetadata(ArtAnchorLayout.BuildingCube, 1f, Vector3.zero, "env_build_site");
            ActiveHandles[targetId] = handle;

            HidePlaceholders(hitbox, ArtAnchorLayout.BuildingCube, handle);

            // 使用按世界尺寸生成的 9-Slice 无拉伸平面网格：无论正方形或长方形建造位，四角校准角标与边线宽度始终 1:1 锐利不变形
            var decal = new GameObject("BuildSiteGridDecal");
            if (!Application.isPlaying)
            {
                decal.hideFlags = HideFlags.DontSave;
            }
            decal.transform.SetParent(anchor, false);
            decal.transform.localPosition = new Vector3(0f, 0.06f, 0f);
            decal.transform.localRotation = Quaternion.identity;
            decal.transform.localScale = Vector3.one;

            MeshFilter mf = decal.AddComponent<MeshFilter>();
            mf.sharedMesh = GetOrCreateBuildSiteMesh(safeW, safeD);

            MeshRenderer mr = decal.AddComponent<MeshRenderer>();
            mr.sharedMaterial = EnsureBuildSiteMaterial();
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;

            handle.MarkActive("env_build_site_grid");
            return handle;
        }

        private static Mesh GetOrCreateBuildSiteMesh(float width, float depth)
        {
            int wKey = Mathf.RoundToInt(width * 100f);
            int dKey = Mathf.RoundToInt(depth * 100f);
            long key = ((long)wKey << 32) | (uint)dKey;
            if (BuildSiteMeshCache.TryGetValue(key, out Mesh cached) && cached != null)
            {
                return cached;
            }

            // 9-Slice 网格：贴图 UV [0..0.24] 与 [0.76..1.0] 为四角 L 型角标与边线安全区，对应固定世界长度 cornerWorld
            const float uvBorder = 0.24f;
            float halfW = width * 0.5f;
            float halfD = depth * 0.5f;
            float cornerWorld = Mathf.Min(0.62f, Mathf.Min(halfW, halfD) * 0.56f);

            float[] xs = { -halfW, -halfW + cornerWorld, halfW - cornerWorld, halfW };
            float[] zs = { -halfD, -halfD + cornerWorld, halfD - cornerWorld, halfD };
            float[] us = { 0f, uvBorder, 1f - uvBorder, 1f };
            float[] vs = { 0f, uvBorder, 1f - uvBorder, 1f };

            var verts = new Vector3[16];
            var uvs = new Vector2[16];
            var norms = new Vector3[16];
            for (int iz = 0; iz < 4; iz++)
            {
                for (int ix = 0; ix < 4; ix++)
                {
                    int idx = iz * 4 + ix;
                    verts[idx] = new Vector3(xs[ix], 0f, zs[iz]);
                    uvs[idx] = new Vector2(us[ix], vs[iz]);
                    norms[idx] = Vector3.up;
                }
            }

            var tris = new int[9 * 6];
            int ti = 0;
            for (int iz = 0; iz < 3; iz++)
            {
                for (int ix = 0; ix < 3; ix++)
                {
                    int bl = iz * 4 + ix;
                    int br = bl + 1;
                    int tl = bl + 4;
                    int tr = tl + 1;
                    tris[ti++] = bl;
                    tris[ti++] = tl;
                    tris[ti++] = tr;
                    tris[ti++] = bl;
                    tris[ti++] = tr;
                    tris[ti++] = br;
                }
            }

            var mesh = new Mesh
            {
                name = $"PL_BuildSiteMesh_{wKey}x{dKey}",
                hideFlags = HideFlags.DontSave,
                vertices = verts,
                uv = uvs,
                normals = norms,
                triangles = tris,
            };
            mesh.RecalculateBounds();
            BuildSiteMeshCache[key] = mesh;
            return mesh;
        }

        private static Material EnsureBuildSiteMaterial()
        {
            if (_buildSiteMaterial != null)
            {
                return _buildSiteMaterial;
            }
            Shader shader = PresentationMaterials.FindSoftParticleShader();
            _buildSiteMaterial = new Material(shader)
            {
                name = "PL_BuildSiteBlueprintGrid",
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                color = Color.white,
                renderQueue = (int)RenderQueue.Transparent - 5,
            };
            Texture2D tex = EnsureBuildSiteTexture();
            if (_buildSiteMaterial.HasProperty("_BaseMap"))
            {
                _buildSiteMaterial.SetTexture("_BaseMap", tex);
            }
            if (_buildSiteMaterial.HasProperty("_SrcBlend"))
            {
                _buildSiteMaterial.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            }
            if (_buildSiteMaterial.HasProperty("_DstBlend"))
            {
                _buildSiteMaterial.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            }
            return _buildSiteMaterial;
        }

        private static Texture2D EnsureBuildSiteTexture()
        {
            if (_buildSiteTex != null)
            {
                return _buildSiteTex;
            }
            const int size = 256;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, false)
            {
                name = "PL_BuildSiteBlueprintTex",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
            };

            var px = new Color[size * size];
            Color accent = new Color(0.52f, 0.90f, 1.0f, 1f);
            Color subtle = new Color(0.28f, 0.68f, 0.88f, 1f);
            Color outline = new Color(0.04f, 0.11f, 0.16f, 1f);
            for (int y = 0; y < size; y++)
            {
                float v = (y + 0.5f) / size;
                int dy = Mathf.Min(y, size - 1 - y);
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size;
                    int dx = Mathf.Min(x, size - 1 - x);
                    int edge = Mathf.Min(dx, dy);

                    // 1. 极通透微蓝工程底（不遮死地面纹理）
                    float a = (edge >= 6) ? 0.08f : 0f;
                    Color c = subtle;

                    // 2. 45° 细斜纹工程规划网格
                    if (edge >= 10 && ((x + y) % 24 < 2))
                    {
                        a = Mathf.Max(a, 0.24f);
                    }

                    // 3. 外沿细虚线框（带 1px 深海蓝外衬增强浅沙地对比度）
                    if (edge >= 4 && edge <= 9)
                    {
                        bool dash = (((dx <= 9 ? y : x) / 14) & 1) == 0;
                        if (dash)
                        {
                            if (edge >= 5 && edge <= 8)
                            {
                                a = Mathf.Max(a, 0.68f);
                                c = accent;
                            }
                            else
                            {
                                a = Mathf.Max(a, 0.42f);
                                c = outline;
                            }
                        }
                    }

                    // 4. 四角加粗直角 L 型工业校准角标（落在 9-Slice 安全区 [0..60] px 内，永不拉伸变形）
                    const int cornerLen = 54;
                    const int cornerThick = 12;
                    bool inCornerHalo = (dx < cornerLen + 2 && dy < cornerThick + 2) || (dy < cornerLen + 2 && dx < cornerThick + 2);
                    bool inCornerL = (dx < cornerLen && dy < cornerThick) || (dy < cornerLen && dx < cornerThick);
                    if (inCornerL && edge >= 2)
                    {
                        a = 0.94f;
                        c = accent;
                    }
                    else if (inCornerHalo && edge >= 1)
                    {
                        a = Mathf.Max(a, 0.48f);
                        c = outline;
                    }

                    // 5. 中心精细施工对准十字准星
                    float cx = Mathf.Abs(u - 0.5f);
                    float cy = Mathf.Abs(v - 0.5f);
                    bool inCross = (cx < 0.088f && cy < 0.009f) || (cy < 0.088f && cx < 0.009f);
                    if (inCross && (cx > 0.018f || cy > 0.018f))
                    {
                        a = Mathf.Max(a, 0.78f);
                        c = accent;
                    }

                    px[y * size + x] = new Color(c.r, c.g, c.b, a);
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            _buildSiteTex = tex;
            return tex;
        }

        private static void ReleaseBuildSiteSharedResources()
        {
            DestroyObject(_buildSiteMaterial);
            DestroyObject(_buildSiteTex);
            _buildSiteMaterial = null;
            _buildSiteTex = null;
            foreach (Mesh m in BuildSiteMeshCache.Values)
            {
                DestroyObject(m);
            }
            BuildSiteMeshCache.Clear();
        }

        /// <summary>按 handle 记录的布局、有效视觉缩放、锚点偏移与当前 hitbox 缩放重算 ArtAnchor。</summary>
        public static void RefreshAnchorLayout(GameObject hitbox)
        {
            if (hitbox == null || !ActiveHandles.TryGetValue(hitbox.GetInstanceID(), out ArtInstanceHandle handle) || handle == null)
            {
                return;
            }

            ApplyAnchorLayout(handle.transform, hitbox.transform, handle.Layout, handle.EffectiveVisualScale, handle.AnchorLocalOffset);
        }

        /// <summary>返回实体真实枪口世界坐标（优先取实例下 skt_muzzle* 挂点，找不到时回退查 art_mount_data.json）。</summary>
        public static bool TryGetMuzzleWorldPosition(GameObject hitbox, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (hitbox == null || !ActiveHandles.TryGetValue(hitbox.GetInstanceID(), out ArtInstanceHandle handle) || handle == null)
            {
                return false;
            }

            Transform anchor = handle.transform;
            Transform exactMuzzle = null;
            Transform firstMuzzle = null;
            Transform[] all = anchor.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null)
                {
                    continue;
                }

                string n = t.name;
                if (string.Equals(n, "skt_muzzle", StringComparison.OrdinalIgnoreCase))
                {
                    exactMuzzle = t;
                    break;
                }

                if (firstMuzzle == null && n.StartsWith("skt_muzzle", StringComparison.OrdinalIgnoreCase))
                {
                    firstMuzzle = t;
                }
            }

            Transform chosen = exactMuzzle ?? firstMuzzle;
            if (chosen != null)
            {
                worldPos = chosen.position;
                return true;
            }

            // 回退查询 art_mount_data.json 中的根空间局部坐标
            Dictionary<string, Vector3> muzzleMap = GetOrLoadMuzzleLocalMap();
            if (muzzleMap == null || muzzleMap.Count == 0)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(handle.AssetId) && muzzleMap.TryGetValue(handle.AssetId, out Vector3 baseMuzzleLocal))
            {
                Transform baseTr = anchor.Find(handle.AssetId);
                if (baseTr == null && anchor.childCount > 0)
                {
                    baseTr = anchor.GetChild(0);
                }

                worldPos = baseTr != null ? baseTr.TransformPoint(baseMuzzleLocal) : anchor.TransformPoint(baseMuzzleLocal);
                return true;
            }

            if (!string.IsNullOrEmpty(handle.WeaponContentId)
                && _contentMap != null
                && _contentMap.TryResolveCatalogKey(handle.WeaponContentId, out string weaponAssetId, out _)
                && muzzleMap.TryGetValue(weaponAssetId, out Vector3 weaponMuzzleLocal))
            {
                Transform weaponTr = FindChildByName(anchor, weaponAssetId);
                if (weaponTr != null)
                {
                    worldPos = weaponTr.TransformPoint(weaponMuzzleLocal);
                    return true;
                }

                worldPos = anchor.TransformPoint(weaponMuzzleLocal);
                return true;
            }

            return false;
        }

        private static Transform FindChildByName(Transform root, string targetName)
        {
            if (root == null || string.IsNullOrEmpty(targetName))
            {
                return null;
            }

            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t != null && string.Equals(t.name, targetName, StringComparison.Ordinal))
                {
                    return t;
                }
            }

            return null;
        }

        private static Dictionary<string, Vector3> GetOrLoadMuzzleLocalMap()
        {
            if (_mountDataLoadAttempted)
            {
                return _mountMuzzleLocalPos;
            }

            _mountDataLoadAttempted = true;
#if UNITY_EDITOR
            string path = Path.Combine(Application.dataPath, "GameRes/Raw/Configs/ArtBinding/art_mount_data.json");
            if (File.Exists(path))
            {
                try
                {
                    _mountMuzzleLocalPos = ParseMuzzleLocalPositions(File.ReadAllText(path));
                }
                catch (Exception)
                {
                    _mountMuzzleLocalPos = null;
                }
            }
#endif
            return _mountMuzzleLocalPos;
        }

        private static Dictionary<string, Vector3> ParseMuzzleLocalPositions(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            MountPoseFile file;
            try
            {
                file = JsonUtility.FromJson<MountPoseFile>(json);
            }
            catch (Exception)
            {
                return null;
            }

            if (file?.entries == null || file.entries.Length == 0)
            {
                return null;
            }

            var result = new Dictionary<string, Vector3>(StringComparer.Ordinal);
            for (int i = 0; i < file.entries.Length; i++)
            {
                MountPoseEntry e = file.entries[i];
                if (e == null || string.IsNullOrEmpty(e.assetId) || e.socketPoses == null || e.socketPoses.Length == 0)
                {
                    continue;
                }

                MountSocketPose chosen = null;
                for (int j = 0; j < e.socketPoses.Length; j++)
                {
                    MountSocketPose sp = e.socketPoses[j];
                    if (sp == null || string.IsNullOrEmpty(sp.name))
                    {
                        continue;
                    }

                    if (string.Equals(sp.name, "skt_muzzle", StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = sp;
                        break;
                    }

                    if (chosen == null && sp.name.StartsWith("skt_muzzle", StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = sp;
                    }
                }

                if (chosen != null)
                {
                    result[e.assetId] = chosen.localPos;
                }
            }

            return result;
        }

        private static void ApplyAnchorLayout(
            Transform anchor,
            Transform hitboxTransform,
            ArtAnchorLayout layout,
            float visualScale,
            Vector3 anchorLocalOffset = default)
        {
            anchor.localRotation = Quaternion.identity;
            float s = visualScale > 0.01f ? visualScale : 1f;
            switch (layout)
            {
                case ArtAnchorLayout.BuildingCube:
                    // 建筑 Cube 非等比缩放且居中抬高半高：先在无旋转的 ArtAnchor 上精确抵消父缩放并贴地，
                    // 子 Prefab 再施加上 ModelForwardAlignment，避免非等比缩放与 -90° 旋转产生错切拉伸。
                    Vector3 ps = hitboxTransform.localScale;
                    float ix = Mathf.Abs(ps.x) > 1e-5f ? 1f / ps.x : 1f;
                    float iy = Mathf.Abs(ps.y) > 1e-5f ? 1f / ps.y : 1f;
                    float iz = Mathf.Abs(ps.z) > 1e-5f ? 1f / ps.z : 1f;
                    anchor.localPosition = new Vector3(0f, -0.5f, 0f);
                    anchor.localScale = new Vector3(ix * s, iy * s, iz * s);
                    break;

                case ArtAnchorLayout.PropCylinder:
                    // Unity Cylinder 原始高度为 2.0（[-1, +1]）：反缩放父节点并下移 -1.0 使正式模型精确接地 y=0，按 visualScale 均匀缩放。
                    Vector3 cs = hitboxTransform.localScale;
                    float cix = Mathf.Abs(cs.x) > 1e-5f ? 1f / cs.x : 1f;
                    float ciy = Mathf.Abs(cs.y) > 1e-5f ? 1f / cs.y : 1f;
                    float ciz = Mathf.Abs(cs.z) > 1e-5f ? 1f / cs.z : 1f;
                    anchor.localPosition = new Vector3(0f, -1f, 0f);
                    anchor.localScale = new Vector3(cix * s, ciy * s, ciz * s);
                    break;

                case ArtAnchorLayout.UnitCapsule:
                    anchor.localPosition = new Vector3(0f, -1f, 0f);
                    anchor.localScale = Vector3.one * s;
                    break;

                default:
                    anchor.localPosition = anchorLocalOffset;
                    anchor.localScale = Vector3.one * s;
                    break;
            }
        }

        private static void HidePlaceholders(GameObject hitbox, ArtAnchorLayout layout, ArtInstanceHandle handle)
        {
            Renderer hitboxRenderer = hitbox.GetComponent<MeshRenderer>();
            if (hitboxRenderer != null && hitboxRenderer.enabled)
            {
                hitboxRenderer.enabled = false;
                handle.RecordHiddenRenderer(hitboxRenderer);
            }

            Transform silhouette = hitbox.transform.Find("Silhouette");
            if (silhouette != null && silhouette.gameObject.activeSelf)
            {
                silhouette.gameObject.SetActive(false);
                handle.RecordHiddenSilhouette(silhouette);
            }

            if (layout == ArtAnchorLayout.TurretHead)
            {
                Transform anchorTransform = handle.transform;
                for (int i = 0; i < hitbox.transform.childCount; i++)
                {
                    Transform child = hitbox.transform.GetChild(i);
                    if (child == anchorTransform)
                    {
                        continue;
                    }

                    Renderer[] childRenderers = child.GetComponentsInChildren<Renderer>(true);
                    for (int r = 0; r < childRenderers.Length; r++)
                    {
                        Renderer renderer = childRenderers[r];
                        if (renderer != null && renderer.enabled)
                        {
                            renderer.enabled = false;
                            handle.RecordHiddenRenderer(renderer);
                        }
                    }
                }
            }
        }

        private static void StripColliders(GameObject root)
        {
            Collider[] colliders = root.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] != null)
                {
                    DestroyObject(colliders[i]);
                }
            }
        }

        private static Dictionary<string, Transform> CollectSockets(Transform root)
        {
            var result = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t != null && t.name.StartsWith("skt_", StringComparison.OrdinalIgnoreCase) && !result.ContainsKey(t.name))
                {
                    result.Add(t.name, t);
                }
            }

            return result;
        }

        private static bool TryFindFirstSocket(
            Dictionary<string, Transform> sockets,
            string[] candidates,
            out string socketName,
            out Transform socketTransform)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                if (sockets.TryGetValue(candidates[i], out socketTransform) && socketTransform != null)
                {
                    socketName = candidates[i];
                    return true;
                }
            }

            socketName = null;
            socketTransform = null;
            return false;
        }

        private static void ApplyTopFillerVisibility(Transform root, bool visible)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null)
                {
                    continue;
                }

                string n = t.name;
                if (n.StartsWith("p_filler", StringComparison.OrdinalIgnoreCase)
                    || n.IndexOf("top_filler", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    t.gameObject.SetActive(visible);
                }
            }
        }

        private static void SetFallbackDiagnostic(
            GameObject hitbox,
            int targetId,
            string kind,
            string contentId,
            string reason,
            string detail)
        {
            UpsertDiagnostic(new DiagnosticRecord
            {
                Target = hitbox,
                TargetInstanceId = targetId,
                EntityName = hitbox != null ? hitbox.name : "(destroyed)",
                Kind = kind ?? string.Empty,
                ContentId = contentId ?? string.Empty,
                AssetId = string.Empty,
                Status = "Fallback",
                ReasonCode = reason ?? ArtResolveReason.AssetNotFound,
                Detail = detail ?? string.Empty,
                Sockets = Array.Empty<string>(),
                PartKeyCount = 0,
                MeshFilterCount = 0,
                PartIndex = null,
            });
        }

        private static void UpsertDiagnostic(DiagnosticRecord record)
        {
            int id = record.TargetInstanceId;
            if (RecordsById.TryGetValue(id, out DiagnosticRecord old))
            {
                int idx = RecordList.IndexOf(old);
                if (idx >= 0)
                {
                    RecordList[idx] = record;
                }
                else
                {
                    RecordList.Add(record);
                }
            }
            else
            {
                RecordList.Add(record);
            }

            RecordsById[id] = record;
        }

        private static void RemoveDiagnostic(int targetId)
        {
            if (RecordsById.TryGetValue(targetId, out DiagnosticRecord old))
            {
                RecordsById.Remove(targetId);
                RecordList.Remove(old);
            }
        }

        private static void DestroyObject(UnityEngine.Object obj)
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
