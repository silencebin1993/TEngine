using System;
using System.Collections.Generic;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Turret;
using GameLogic.View.Presentation.Vehicle;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 正式美术资产运行时驱动自动桥接（全平台：Editor 与 Player Build 统一走 IArtAssetSource / YooAsset 异步加载与引用计数）：
    /// 当 <see cref="ArtViewFactory"/> 将正式 3D Prefab 装配至实体命中盒时，按对应功能开关自动接入：
    /// - 建筑 → <see cref="BuildingWorkAnimSystem"/>（旋转/往复/开合关节 + PBR 自发光状态，并随真实建筑供电/损坏状态实时同步）
    /// - 炮塔与机甲武器头 → <see cref="TurretRigSystem"/>（平滑偏航、俯仰、炮管后坐、底盘冲量，并实时同步 CombatSite 炮塔朝向）
    /// - 载具与敌方单位 → <see cref="LocomotionDriverModule"/>（轮式滚动转向、履带差速、悬浮掘进、六足 4 材质 PBR VAT）
    /// 卸除/关开关/切区时严格成对注销、释放资产句柄并恢复被 VAT 覆盖隐藏的静态渲染器，零泄漏、零隐身、零改动玩法哈希。
    /// </summary>
    public static class FormalArtRuntimeBridge
    {
        private const string VatMergedMeshLocation = "mch_player_legged_vat_merged";

        private static readonly string[] VatMaterialLocations =
        {
            "mch_player_legged_vat_material",
            "mch_player_legged_vat_leg_upper",
            "mch_player_legged_vat_leg_lower",
            "mch_player_legged_vat_leg_foot",
        };

        private sealed class BindingRecord
        {
            public int TargetId;
            public int Token;
            public string BuildingKey;
            public string BuildingLocalKey;
            public BuildingWorkState LastBuildingState;
            public int TurretKey;
            public int LocomotionKey;
            public GameObject VatOverlayGo;
            public MeshRenderer[] HiddenStaticLeggedRenderers;
        }

        private static readonly Dictionary<int, BindingRecord> Bindings = new Dictionary<int, BindingRecord>(64);
        private static readonly List<BindingRecord> BuildingBindings = new List<BindingRecord>(32);

        private static bool _installed;
        private static int _nextToken = 1;
        private static int _vatAssetGeneration = 1;
        private static bool _vatLoading;
        private static IArtAssetSource _vatAssetSource;
        private static Mesh _cachedVatMesh;
        private static Material[] _cachedVatMaterials;

        public static int ActiveBindingCount => Bindings.Count;
        public static bool HasCachedVatAssets => _cachedVatMesh != null && _cachedVatMaterials != null;

        public static void Install()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            ArtViewFactory.OnArtDressed += HandleArtDressed;
            ArtViewFactory.OnArtUndressed += HandleArtUndressed;
            PresentationHooks.MachineViewAttached += HandleMachineViewAttached;
            BuildingWorkAnimModule.OnBeforeTick = SyncBuildingStatesFromCampaign;
            TurretRigModule.OnBeforeTick = SyncTurretsFromCampaign;
        }

        public static void Uninstall()
        {
            if (!_installed)
            {
                return;
            }
            _installed = false;
            ArtViewFactory.OnArtDressed -= HandleArtDressed;
            ArtViewFactory.OnArtUndressed -= HandleArtUndressed;
            PresentationHooks.MachineViewAttached -= HandleMachineViewAttached;
            if (BuildingWorkAnimModule.OnBeforeTick == SyncBuildingStatesFromCampaign)
            {
                BuildingWorkAnimModule.OnBeforeTick = null;
            }
            if (TurretRigModule.OnBeforeTick == SyncTurretsFromCampaign)
            {
                TurretRigModule.OnBeforeTick = null;
            }
            ClearAllBindings();
            ReleaseCachedVatAssets();
        }

        public static void ClearAllBindings()
        {
            if (Bindings.Count == 0)
            {
                return;
            }

            foreach (KeyValuePair<int, BindingRecord> kv in Bindings)
            {
                ReleaseRecord(kv.Value);
            }
            Bindings.Clear();
            BuildingBindings.Clear();
        }

        /// <summary>释放已缓存的 5 个六足 VAT 资产（1 网格 + 4 材质），确保 YooAsset / Editor 句柄严格归零。</summary>
        public static void ReleaseCachedVatAssets()
        {
            _vatAssetGeneration++;
            _vatLoading = false;
            IArtAssetSource source = _vatAssetSource;
            _vatAssetSource = null;

            if (source != null)
            {
                if (_cachedVatMesh != null)
                {
                    source.Release(_cachedVatMesh);
                }
                if (_cachedVatMaterials != null)
                {
                    for (int i = 0; i < _cachedVatMaterials.Length; i++)
                    {
                        if (_cachedVatMaterials[i] != null)
                        {
                            source.Release(_cachedVatMaterials[i]);
                        }
                    }
                }
            }

            _cachedVatMesh = null;
            _cachedVatMaterials = null;
        }

        /// <summary>全平台（Editor + Player Build）经 IArtAssetSource 异步预加载 4-Submesh 六足 VAT 网格与 4 份共享 PBR 材质。</summary>
        public static async UniTask<bool> PreloadLeggedVatAssetsAsync()
        {
            if (_cachedVatMesh != null && _cachedVatMaterials != null)
            {
                return true;
            }

            IArtAssetSource source = ArtViewFactory.ActiveSource;
            if (source == null)
            {
                return false;
            }

            int gen = _vatAssetGeneration;
            _vatLoading = true;
            Mesh mesh = null;
            var mats = new Material[VatMaterialLocations.Length];
            int loadedMatCount = 0;

            try
            {
                mesh = await source.LoadMeshAsync(VatMergedMeshLocation);
                if (mesh == null || mesh.subMeshCount != LeggedVatDriver.ExpectedSubMeshCount)
                {
                    if (mesh != null)
                    {
                        source.Release(mesh);
                    }
                    return false;
                }

                for (int i = 0; i < VatMaterialLocations.Length; i++)
                {
                    mats[i] = await source.LoadMaterialAsync(VatMaterialLocations[i]);
                    if (mats[i] == null)
                    {
                        source.Release(mesh);
                        for (int j = 0; j < loadedMatCount; j++)
                        {
                            if (mats[j] != null)
                            {
                                source.Release(mats[j]);
                            }
                        }
                        return false;
                    }
                    loadedMatCount++;
                }
            }
            catch (Exception)
            {
                if (mesh != null)
                {
                    source.Release(mesh);
                }
                for (int j = 0; j < loadedMatCount; j++)
                {
                    if (mats[j] != null)
                    {
                        source.Release(mats[j]);
                    }
                }
                return false;
            }
            finally
            {
                if (gen == _vatAssetGeneration)
                {
                    _vatLoading = false;
                }
            }

            if (gen != _vatAssetGeneration || !_installed || (_cachedVatMesh != null && _cachedVatMaterials != null))
            {
                source.Release(mesh);
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] != null)
                    {
                        source.Release(mats[i]);
                    }
                }
                return _cachedVatMesh != null && _cachedVatMaterials != null;
            }

            _vatAssetSource = source;
            _cachedVatMesh = mesh;
            _cachedVatMaterials = mats;
            return true;
        }

        private static void HandleArtDressed(GameObject hitbox, string kind, string contentId, ArtInstanceHandle handle)
        {
            if (hitbox == null || handle == null || !PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId))
            {
                return;
            }

            int targetId = hitbox.GetInstanceID();
            if (Bindings.TryGetValue(targetId, out BindingRecord existing))
            {
                ReleaseRecord(existing);
                Bindings.Remove(targetId);
                BuildingBindings.Remove(existing);
            }

            var rec = new BindingRecord
            {
                TargetId = targetId,
                Token = _nextToken++,
            };
            bool anyBound = false;
            Transform anchor = handle.transform;
            string assetId = handle.AssetId ?? string.Empty;

            if (string.Equals(kind, "building", StringComparison.OrdinalIgnoreCase))
            {
                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.BldAnimId))
                {
                    string bldKey = $"art_bld_{targetId}";
                    string localKey = ExtractBuildingLocalKey(hitbox.name);
                    BuildingWorkState initialState = ResolveBuildingWorkState(localKey);
                    int parts = BuildingWorkAnimSystem.Register(bldKey, anchor, initialState);
                    if (parts > 0 || BuildingWorkAnimSystem.TryGetState(bldKey, out _))
                    {
                        rec.BuildingKey = bldKey;
                        rec.BuildingLocalKey = localKey;
                        rec.LastBuildingState = initialState;
                        BuildingBindings.Add(rec);
                        anyBound = true;
                    }
                }
            }
            else if (string.Equals(kind, "turret", StringComparison.OrdinalIgnoreCase))
            {
                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.TurretRigId))
                {
                    // 若处于正式战役中，由 TurretRigAdapter.SyncAllFromSite 按 record.Serial 统一绑定 head（避免双键竞争同一骨骼）；
                    // 否则（独立预览/沙盒无战役状态）仍以 targetId 键自动注册。
                    if (CampaignSession.Current != null && !string.IsNullOrEmpty(WorldView.ObservedSiteId))
                    {
                        SyncTurretsFromCampaign(forceRebind: true);
                    }
                    else
                    {
                        int tKey = unchecked((int)(0x40000000u | ((uint)targetId & 0x3FFFFFFFu)));
                        TurretRigSystem.Register(tKey, anchor, TurretFireArc.Direct, 0, VehicleArchetype.Fixed, handle);
                        rec.TurretKey = tKey;
                        anyBound = true;
                    }
                }
            }
            else if (string.Equals(kind, "machine", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "chassis", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "enemy", StringComparison.OrdinalIgnoreCase))
            {
                int logicKey = VehicleRigAdapter.TryGetLogicId(hitbox, out int mappedId) ? mappedId : targetId;

                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId)
                    && LocomotionDriverModule.ActiveInstance != null)
                {
                    string lower = (contentId + "_" + assetId).ToLowerInvariant();
                    InspectLocomotionNodes(anchor, out bool hasTrackNodes, out bool hasWheelNodes, out bool hasDrillNodes, out bool hasThrusterOrRotorNodes);

                    if (lower.Contains("legged"))
                    {
                        Transform modelChild = anchor.childCount > 0 ? anchor.GetChild(0) : anchor;
                        if (LeggedIkGaitSystem.HasValidHexapodRig(anchor)
                            && LocomotionDriverModule.ActiveInstance.RegisterLeggedIk(logicKey, anchor, modelChild))
                        {
                            // 方案 1：实战玩家六足保持原生 18 关节 + 19 共享材质节点激活，直走世界空间锁脚 2-Link IK
                            rec.LocomotionKey = logicKey;
                            anyBound = true;
                        }
                        else
                        {
                            // 安全回退：若资产不具备完整 6×3 腿部层级，经 IArtAssetSource 异步挂接位移锁相 4 材质 VAT
                            anyBound = true;
                            AttachLeggedVatOverlayAsync(rec, hitbox, anchor, logicKey).Forget();
                        }
                    }
                    else if (hasTrackNodes || lower.Contains("track") || lower.Contains("colossus"))
                    {
                        LocomotionDriverModule.ActiveInstance.RegisterTracked(logicKey, anchor);
                        if (hasDrillNodes || lower.Contains("burrow"))
                        {
                            Transform modelChild = anchor.childCount > 0 ? anchor.GetChild(0) : null;
                            LocomotionDriverModule.ActiveInstance.AttachHoverBurrowSpinner(logicKey, anchor, modelChild, enableHoverMotion: false);
                        }
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                    }
                    else if (hasWheelNodes || lower.Contains("wheel") || lower.Contains("caravan"))
                    {
                        LocomotionDriverModule.ActiveInstance.RegisterWheeled(logicKey, anchor);
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                    }
                    else if (hasThrusterOrRotorNodes || hasDrillNodes
                             || lower.Contains("hover") || lower.Contains("burrow")
                             || lower.Contains("drone") || lower.Contains("worm")
                             || lower.Contains("air") || lower.Contains("flyer"))
                    {
                        bool enableHover = lower.Contains("hover") || lower.Contains("drone")
                                           || lower.Contains("air") || lower.Contains("flyer");
                        // 传入 Prefab 子节点作为 bodyNode，避免与 VehicleRigSystem Slot C 抢写 ArtAnchor 自身局部变换
                        Transform modelChild = anchor.childCount > 0 ? anchor.GetChild(0) : null;
                        LocomotionDriverModule.ActiveInstance.RegisterHoverBurrow(logicKey, anchor, modelChild, enableHover);
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                    }
                }

                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.TurretRigId)
                    && HasTurretYawJoint(anchor))
                {
                    int tKey = unchecked((int)(0x40000000u | ((uint)targetId & 0x3FFFFFFFu)));
                    VehicleArchetype arch = VehicleRigAdapter.ArchetypeOf(contentId);
                    TurretRigSystem.Register(tKey, anchor, TurretFireArc.Direct, logicKey, arch, handle);
                    rec.TurretKey = tKey;
                    anyBound = true;
                }
            }

            if (anyBound)
            {
                Bindings[targetId] = rec;
            }
        }

        private static void HandleMachineViewAttached(HomeValleyMachineMarker marker)
        {
            if (!_installed || marker?.View == null)
            {
                return;
            }

            int targetId = marker.View.gameObject.GetInstanceID();
            if (!Bindings.TryGetValue(targetId, out BindingRecord rec))
            {
                return;
            }

            if (rec.LocomotionKey != 0 && rec.LocomotionKey != marker.LogicId)
            {
                if (LocomotionDriverModule.ActiveInstance != null
                    && LocomotionDriverModule.ActiveInstance.RebindKey(rec.LocomotionKey, marker.LogicId))
                {
                    rec.LocomotionKey = marker.LogicId;
                }
            }
        }

        private static void HandleArtUndressed(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return;
            }

            int targetId = hitbox.GetInstanceID();
            if (Bindings.TryGetValue(targetId, out BindingRecord rec))
            {
                ReleaseRecord(rec);
                Bindings.Remove(targetId);
                BuildingBindings.Remove(rec);
            }
        }

        private static void ReleaseRecord(BindingRecord rec)
        {
            if (rec == null)
            {
                return;
            }

            rec.Token = -1;
            if (!string.IsNullOrEmpty(rec.BuildingKey))
            {
                BuildingWorkAnimSystem.Unregister(rec.BuildingKey);
                rec.BuildingKey = null;
            }
            if (rec.TurretKey != 0)
            {
                TurretRigSystem.Unregister(rec.TurretKey);
                rec.TurretKey = 0;
            }
            if (rec.LocomotionKey != 0)
            {
                LocomotionDriverModule.ActiveInstance?.Unregister(rec.LocomotionKey);
                rec.LocomotionKey = 0;
            }
            if (rec.VatOverlayGo != null)
            {
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(rec.VatOverlayGo);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(rec.VatOverlayGo);
                }
                rec.VatOverlayGo = null;
            }
            // 还原被 VAT 覆盖隐藏的静态 p_hull / p_leg_* 渲染器，彻底防止关开关或卸载后六足隐身
            if (rec.HiddenStaticLeggedRenderers != null)
            {
                for (int i = 0; i < rec.HiddenStaticLeggedRenderers.Length; i++)
                {
                    if (rec.HiddenStaticLeggedRenderers[i] != null)
                    {
                        rec.HiddenStaticLeggedRenderers[i].enabled = true;
                    }
                }
                rec.HiddenStaticLeggedRenderers = null;
            }
        }

        private static async UniTaskVoid AttachLeggedVatOverlayAsync(BindingRecord rec, GameObject hitbox, Transform anchor, int logicKey)
        {
            int tokenAtStart = rec.Token;
            bool loaded = await PreloadLeggedVatAssetsAsync();
            if (!loaded || !_installed || rec.Token != tokenAtStart || anchor == null)
            {
                return;
            }
            if (!PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId)
                || !PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId)
                || LocomotionDriverModule.ActiveInstance == null)
            {
                return;
            }
            if (!Bindings.TryGetValue(rec.TargetId, out BindingRecord current) || !ReferenceEquals(current, rec))
            {
                return;
            }

            int resolvedKey = hitbox != null && VehicleRigAdapter.TryGetLogicId(hitbox, out int mappedId) ? mappedId : logicKey;
            if (TryAttachLeggedVatOverlay(anchor, resolvedKey, _cachedVatMesh, _cachedVatMaterials,
                out GameObject vatGo, out Renderer vatRenderer, out MeshRenderer[] hiddenRenderers))
            {
                rec.VatOverlayGo = vatGo;
                rec.HiddenStaticLeggedRenderers = hiddenRenderers;
                rec.LocomotionKey = resolvedKey;
                LocomotionDriverModule.ActiveInstance.RegisterLeggedVat(
                    resolvedKey,
                    vatRenderer,
                    LeggedVatDriver.DeterministicPhase(resolvedKey),
                    usingMergedVat: true);
            }
        }

        private static void SyncBuildingStatesFromCampaign()
        {
            int count = BuildingBindings.Count;
            if (count == 0)
            {
                return;
            }
            CampaignState state = CampaignSession.Current;
            if (state?.BuildingRecords == null || state.BuildingRecords.Length == 0)
            {
                return;
            }

            for (int i = 0; i < count; i++)
            {
                BindingRecord rec = BuildingBindings[i];
                if (string.IsNullOrEmpty(rec.BuildingKey) || string.IsNullOrEmpty(rec.BuildingLocalKey))
                {
                    continue;
                }

                BuildingWorkState next = ResolveBuildingWorkState(rec.BuildingLocalKey, state);
                if (next != rec.LastBuildingState)
                {
                    rec.LastBuildingState = next;
                    BuildingWorkAnimSystem.SetState(rec.BuildingKey, next);
                }
            }
        }

        private static void SyncTurretsFromCampaign() => SyncTurretsFromCampaign(false);

        private static void SyncTurretsFromCampaign(bool forceRebind)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            string siteId = WorldView.ObservedSiteId;
            if (string.IsNullOrEmpty(siteId))
            {
                return;
            }
            CombatSite site = CombatSites.Get(siteId);
            if (site != null && !site.IsDisposed)
            {
                if (forceRebind)
                {
                    TurretRigAdapter.RebindAllFromSite(site, state);
                }
                else
                {
                    TurretRigAdapter.SyncAllFromSite(site, state);
                }
            }
        }

        private static string ExtractBuildingLocalKey(string hitboxName)
        {
            if (string.IsNullOrEmpty(hitboxName))
            {
                return null;
            }
            const string prefix = "Building_";
            return hitboxName.StartsWith(prefix, StringComparison.Ordinal)
                ? hitboxName.Substring(prefix.Length)
                : null;
        }

        private static BuildingWorkState ResolveBuildingWorkState(string localKey, CampaignState state = null)
        {
            state ??= CampaignSession.Current;
            BuildingRecord[] records = state?.BuildingRecords;
            if (string.IsNullOrEmpty(localKey) || records == null)
            {
                return BuildingWorkState.Running;
            }

            for (int i = 0; i < records.Length; i++)
            {
                BuildingRecord b = records[i];
                if (b == null || string.IsNullOrEmpty(b.BuildingId))
                {
                    continue;
                }
                if (MatchesLocalKey(b.BuildingId, localKey))
                {
                    bool activelyRunning = b.PowerState == BuildingPowerState.Powered
                                           && b.ConstructionState == BuildingConstructionState.Operational;
                    if (activelyRunning && ProductionService.TryGet(b.BuildingId, out ProductionService.Producer p))
                    {
                        activelyRunning = p.State == ProdState.Working;
                    }
                    return BuildingWorkAnimSystem.MapState(b.ConstructionState, b.PowerState, activelyRunning);
                }
            }

            return BuildingWorkState.Running;
        }

        private static bool MatchesLocalKey(string buildingId, string localKey)
        {
            if (string.Equals(buildingId, localKey, StringComparison.Ordinal))
            {
                return true;
            }
            int colon = buildingId.LastIndexOf(':');
            if (colon >= 0 && colon + 1 < buildingId.Length)
            {
                return string.CompareOrdinal(buildingId, colon + 1, localKey, 0, localKey.Length) == 0
                       && (buildingId.Length - colon - 1) == localKey.Length;
            }
            return false;
        }

        private static void InspectLocomotionNodes(
            Transform root,
            out bool hasTrackNodes,
            out bool hasWheelNodes,
            out bool hasDrillNodes,
            out bool hasThrusterOrRotorNodes)
        {
            hasTrackNodes = false;
            hasWheelNodes = false;
            hasDrillNodes = false;
            hasThrusterOrRotorNodes = false;
            if (root == null)
            {
                return;
            }

            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root)
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                if (lower.StartsWith("skt_", StringComparison.Ordinal))
                {
                    continue;
                }

                if (lower.Contains("p_track_belt")
                    || lower.StartsWith("j_track", StringComparison.Ordinal)
                    || lower.Contains("p_track"))
                {
                    hasTrackNodes = true;
                }
                else
                {
                    Renderer r = t.GetComponent<Renderer>();
                    if (r != null)
                    {
                        Material[] mats = r.sharedMaterials;
                        for (int m = 0; mats != null && m < mats.Length; m++)
                        {
                            if (mats[m] != null && mats[m].HasProperty(PresentationMaterials.TrackScrollPropId))
                            {
                                hasTrackNodes = true;
                                break;
                            }
                        }
                    }
                }

                if ((lower.Contains("p_wheel") || lower.Contains("j_wheel")) && !lower.Contains("fender"))
                {
                    hasWheelNodes = true;
                }

                if (lower.Contains("j_drill") || lower.Contains("p_drill")
                    || lower.Contains("cutter") || lower.Contains("auger")
                    || lower.Contains("rotary_cutter_head"))
                {
                    hasDrillNodes = true;
                }

                if (lower.Contains("j_thruster") || lower.Contains("j_rotor"))
                {
                    hasThrusterOrRotorNodes = true;
                }
            }
        }

        private static bool HasTurretYawJoint(Transform root)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                string n = all[i].name;
                if (string.Equals(n, "j_turret_yaw", StringComparison.Ordinal)
                    || string.Equals(n, "p_turret", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 为正式 mch_player_legged_base 挂载 4-Submesh PBR VAT 渲染节点，仅隐藏静态机身与 18 条静态腿节网格，
        /// 完整保留 skt_weapon / skt_mod_* / skt_func_* 挂点上挂载的武器与模块。
        /// </summary>
        private static bool TryAttachLeggedVatOverlay(
            Transform anchor,
            int logicKey,
            Mesh merged,
            Material[] mats,
            out GameObject overlayGo,
            out Renderer vatRenderer,
            out MeshRenderer[] hiddenRenderers)
        {
            overlayGo = null;
            vatRenderer = null;
            hiddenRenderers = null;

            if (anchor == null || merged == null || mats == null || merged.subMeshCount != LeggedVatDriver.ExpectedSubMeshCount)
            {
                return false;
            }

            Transform baseModel = anchor.childCount > 0 ? anchor.GetChild(0) : null;
            if (baseModel == null)
            {
                return false;
            }

            overlayGo = new GameObject("LeggedVatMesh");
            overlayGo.transform.SetParent(baseModel, false);
            overlayGo.transform.localPosition = Vector3.zero;
            overlayGo.transform.localRotation = Quaternion.identity;
            overlayGo.transform.localScale = Vector3.one;

            MeshFilter mf = overlayGo.AddComponent<MeshFilter>();
            MeshRenderer vatMr = overlayGo.AddComponent<MeshRenderer>();
            if (!LeggedVatDriver.TryApplyMergedVatSetup(
                mf,
                vatMr,
                merged,
                mats,
                LeggedVatDriver.DeterministicPhase(logicKey),
                0f))
            {
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(overlayGo);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(overlayGo);
                }
                overlayGo = null;
                return false;
            }

            // 仅隐藏原生机身和 18 条腿节静态渲染器，不触碰挂在 skt_weapon / skt_mod_* 下的武器模块渲染器
            MeshRenderer[] renderers = baseModel.GetComponentsInChildren<MeshRenderer>(true);
            var hidden = new List<MeshRenderer>(20);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null || ReferenceEquals(mr, vatMr) || !mr.enabled)
                {
                    continue;
                }
                string n = mr.gameObject.name;
                if (string.Equals(n, "p_hull", StringComparison.Ordinal)
                    || n.StartsWith("p_leg_", StringComparison.Ordinal))
                {
                    mr.enabled = false;
                    hidden.Add(mr);
                }
            }

            hiddenRenderers = hidden.ToArray();
            vatRenderer = vatMr;
            return true;
        }
    }
}
