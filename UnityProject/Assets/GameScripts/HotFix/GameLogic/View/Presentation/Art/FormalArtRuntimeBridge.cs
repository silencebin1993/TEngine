using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim.Combat;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Combat;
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
        private const float HoverBaseClearanceY = 0.08f;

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
            public GameObject Hitbox;
            public string BuildingKey;
            public string BuildingLocalKey;
            public BuildingWorkState LastBuildingState;
            public int TurretKey;
            public int LocomotionKey;
            public int SecondaryJointKey;
            public int MachineLogicId;
            public VehicleArchetype ChassisArchetype;
            public bool HasChassisCompliance;
            public float ChassisHalfLength;
            public float ChassisHalfWidth;
            public float ChassisJounceMax;
            public float ChassisDroopMax;
            public float ChassisBellyClearance;
            public Transform HoverLiftedModel;
            public Vector3 HoverBaseLocalPos;
            public bool HasLastCombatSample;
            public float LastCombatCycle;
            public double LastNextFireAt;
            public float LastCombatHealth;
            public GameObject VatOverlayGo;
            public MeshRenderer[] HiddenStaticLeggedRenderers;
        }

        private static readonly Dictionary<int, BindingRecord> Bindings = new Dictionary<int, BindingRecord>(64);
        private static readonly Dictionary<int, string> EnemyInstanceByTargetId = new Dictionary<int, string>(32);
        private static readonly List<BindingRecord> BuildingBindings = new List<BindingRecord>(32);
        private static readonly List<BindingRecord> UnitTurretBindings = new List<BindingRecord>(32);
        private static readonly Dictionary<int, int> ScratchUnitSlotByTransformId = new Dictionary<int, int>(64);
        private static readonly Dictionary<int, int> ScratchUnitSlotByUnitId = new Dictionary<int, int>(64);
        private static readonly Dictionary<string, BuildingRecord> CachedBuildingByLocalKey = new Dictionary<string, BuildingRecord>(64, StringComparer.Ordinal);
        private static readonly HashSet<Transform> ScratchClaimedJoints = new HashSet<Transform>();
        private static readonly List<Transform> ScratchInspectTransforms = new List<Transform>(64);
        private static BuildingRecord[] _cachedBuildingRecordsRef;
        private static int _cachedBuildingRecordsLen = -1;
        private static int _lastUnitTurretCombatRev = int.MinValue;
        private static string _lastUnitTurretSiteId;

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
            ArtSecondaryJointSystem.IsEnabled = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);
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
            ArtSecondaryJointSystem.IsEnabled = false;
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
            RaidEnemyArtPresenter.Clear();
            EnemyInstanceByTargetId.Clear();
            PresentationCombatBridge.ClearEnemyViews();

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
            UnitTurretBindings.Clear();
            ScratchUnitSlotByTransformId.Clear();
            ScratchUnitSlotByUnitId.Clear();
            CachedBuildingByLocalKey.Clear();
            _cachedBuildingRecordsRef = null;
            _cachedBuildingRecordsLen = -1;
            _lastUnitTurretCombatRev = int.MinValue;
            _lastUnitTurretSiteId = null;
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
            if ((string.Equals(kind, "enemy", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(kind, "boss", StringComparison.OrdinalIgnoreCase))
                && hitbox.name.StartsWith("Enemy_", StringComparison.Ordinal))
            {
                string enemyInstanceId = hitbox.name.Substring(6);
                EnemyInstanceByTargetId[targetId] = enemyInstanceId;
                PresentationCombatBridge.RegisterEnemyView(enemyInstanceId, contentId, hitbox.transform);
            }

            if (Bindings.TryGetValue(targetId, out BindingRecord existing))
            {
                ReleaseRecord(existing);
                Bindings.Remove(targetId);
                BuildingBindings.Remove(existing);
                UnitTurretBindings.Remove(existing);
            }

            var rec = new BindingRecord
            {
                TargetId = targetId,
                Token = _nextToken++,
                Hitbox = hitbox,
            };
            bool anyBound = false;
            Transform anchor = handle.transform;
            string assetId = handle.AssetId ?? string.Empty;

            if (string.Equals(kind, "building", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "logistics", StringComparison.OrdinalIgnoreCase))
            {
                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.BldAnimId))
                {
                    string bldKey = $"art_bld_{targetId}";
                    bool isLogistics = string.Equals(kind, "logistics", StringComparison.OrdinalIgnoreCase);
                    string localKey = isLogistics ? null : ExtractBuildingLocalKey(hitbox.name);
                    BuildingWorkState initialState = isLogistics ? BuildingWorkState.Running : ResolveBuildingWorkState(localKey);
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
                ScratchClaimedJoints.Clear();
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
                    CollectPrimaryTurretJoints(anchor, ScratchClaimedJoints);
                }

                int secKey = unchecked((int)(0x60000000u | ((uint)targetId & 0x1FFFFFFFu)));
                if (ArtSecondaryJointSystem.Register(secKey, anchor, ScratchClaimedJoints, allowLandingLegJoints: false) > 0)
                {
                    rec.SecondaryJointKey = secKey;
                    anyBound = true;
                }
                ScratchClaimedJoints.Clear();
            }
            else if (string.Equals(kind, "machine", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "chassis", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "enemy", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "boss", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "weapon", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "module", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, "env", StringComparison.OrdinalIgnoreCase))
            {
                bool hasMappedLogicId = VehicleRigAdapter.TryGetLogicId(hitbox, out int mappedId);
                int logicKey = hasMappedLogicId ? mappedId : targetId;
                bool isPlayerMachine = string.Equals(kind, "machine", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(kind, "chassis", StringComparison.OrdinalIgnoreCase);
                string lower = (contentId + "_" + assetId).ToLowerInvariant();
                bool isDropPod = lower.Contains("drop_pod");
                ScratchClaimedJoints.Clear();

                ResolveChassisGroundProfile(
                    lower,
                    out float chassisHalfLength,
                    out float chassisHalfWidth,
                    out float chassisJounce,
                    out float chassisDroop,
                    out float chassisBelly,
                    out float trackHalfWidth);
                VehicleArchetype arch = VehicleRigAdapter.ArchetypeOf(contentId);
                rec.MachineLogicId = hasMappedLogicId ? mappedId : 0;
                rec.ChassisArchetype = arch;
                rec.HasChassisCompliance = isPlayerMachine;
                rec.ChassisHalfLength = chassisHalfLength;
                rec.ChassisHalfWidth = chassisHalfWidth;
                rec.ChassisJounceMax = chassisJounce;
                rec.ChassisDroopMax = chassisDroop;
                rec.ChassisBellyClearance = chassisBelly;

                if (isPlayerMachine && VehicleRigSystem.IsRegistered(logicKey))
                {
                    VehicleRigSystem.SetGroundCompliance(logicKey, chassisHalfLength, chassisHalfWidth, chassisJounce, chassisDroop, chassisBelly);
                }

                // 悬浮底盘对齐 VehicleDynamicsLab 实调基础离地间隙（0.08m），防止低谷起伏裙板穿地
                if (lower.Contains("hover") && anchor.childCount > 0)
                {
                    Transform modelChild = anchor.GetChild(0);
                    if (modelChild != null)
                    {
                        rec.HoverLiftedModel = modelChild;
                        rec.HoverBaseLocalPos = modelChild.localPosition;
                        modelChild.localPosition = rec.HoverBaseLocalPos + new Vector3(0f, HoverBaseClearanceY, 0f);
                        anyBound = true;
                    }
                }

                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.VehGroundId)
                    && LocomotionDriverModule.ActiveInstance != null)
                {
                    InspectLocomotionNodes(
                        anchor,
                        out bool hasTrackNodes,
                        out bool hasWheelNodes,
                        out bool hasDrillNodes,
                        out bool hasThrusterOrRotorNodes,
                        out bool hasQuadrupedLegNodes);

                    if (isDropPod)
                    {
                        hasQuadrupedLegNodes = false;
                    }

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
                        CollectClaimedLocomotionJoints(anchor, ScratchClaimedJoints, legs: true);
                    }
                    else if (hasTrackNodes || lower.Contains("track") || lower.Contains("colossus"))
                    {
                        LocomotionDriverModule.ActiveInstance.RegisterTracked(
                            logicKey,
                            anchor,
                            TrackedLocomotionDriver.DefaultWheelRadius,
                            trackHalfWidth,
                            chassisHalfLength,
                            chassisHalfWidth);
                        if (hasDrillNodes || lower.Contains("burrow"))
                        {
                            Transform modelChild = anchor.childCount > 0 ? anchor.GetChild(0) : null;
                            LocomotionDriverModule.ActiveInstance.AttachHoverBurrowSpinner(logicKey, anchor, modelChild, enableHoverMotion: false);
                        }
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                        CollectClaimedLocomotionJoints(anchor, ScratchClaimedJoints, tracks: true, wheels: true, drillsRotorsThrusters: hasDrillNodes || lower.Contains("burrow"));
                    }
                    else if (hasWheelNodes || lower.Contains("wheel") || lower.Contains("caravan"))
                    {
                        LocomotionDriverModule.ActiveInstance.RegisterWheeled(
                            logicKey,
                            anchor,
                            WheeledLocomotionDriver.DefaultWheelRadius,
                            chassisHalfLength,
                            chassisHalfWidth);
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                        CollectClaimedLocomotionJoints(anchor, ScratchClaimedJoints, wheels: true);
                    }
                    else if (hasQuadrupedLegNodes)
                    {
                        QuadrupedLegLocomotionDriver quad = LocomotionDriverModule.ActiveInstance.RegisterQuadruped(logicKey, anchor);
                        if (quad != null)
                        {
                            quad.CollectClaimedTransforms(ScratchClaimedJoints);
                            rec.LocomotionKey = logicKey;
                            anyBound = true;
                        }
                    }
                    else if (hasThrusterOrRotorNodes || hasDrillNodes
                             || lower.Contains("hover") || lower.Contains("burrow")
                             || lower.Contains("drone") || lower.Contains("worm")
                             || lower.Contains("air") || lower.Contains("flyer"))
                    {
                        // 玩家悬浮机由 VehicleRigSystem 统一驱动起伏与加减速俯仰，禁用 HoverBurrow 的机身重复晃动（保留升力扇自旋与气垫裙板压缩）
                        bool drivenByRig = isPlayerMachine || VehicleRigSystem.IsRegistered(logicKey);
                        bool enableHover = !drivenByRig
                                           && (lower.Contains("hover") || lower.Contains("drone")
                                               || lower.Contains("air") || lower.Contains("flyer"));
                        // 传入 Prefab 子节点作为 bodyNode，避免与 VehicleRigSystem Slot C 抢写 ArtAnchor 自身局部变换
                        Transform modelChild = anchor.childCount > 0 ? anchor.GetChild(0) : null;
                        LocomotionDriverModule.ActiveInstance.RegisterHoverBurrow(
                            logicKey,
                            anchor,
                            modelChild,
                            enableHover,
                            halfLength: chassisHalfLength,
                            halfWidth: chassisHalfWidth);
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                        CollectClaimedLocomotionJoints(anchor, ScratchClaimedJoints, drillsRotorsThrusters: true);
                    }
                }

                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.TurretRigId)
                    && HasTurretYawJoint(anchor))
                {
                    int tKey = unchecked((int)(0x40000000u | ((uint)targetId & 0x3FFFFFFFu)));
                    TurretRigSystem.Register(tKey, anchor, TurretFireArc.Direct, logicKey, arch, handle);
                    rec.TurretKey = tKey;
                    UnitTurretBindings.Add(rec);
                    anyBound = true;
                    CollectPrimaryTurretJoints(anchor, ScratchClaimedJoints);
                }

                // 通用次级功能关节驱动（13 Boss / 30 敌军非行走件 / 13 玩家武器与模块附属件），严格避开已认领的主驱动节点
                // 投送舱着陆支脚在接地待机时保持静止不摆动（allowLandingLegJoints: false）
                int secKey = unchecked((int)(0x60000000u | ((uint)targetId & 0x1FFFFFFFu)));
                if (ArtSecondaryJointSystem.Register(secKey, anchor, ScratchClaimedJoints, allowLandingLegJoints: false) > 0)
                {
                    rec.SecondaryJointKey = secKey;
                    anyBound = true;
                }
                ScratchClaimedJoints.Clear();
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

            rec.MachineLogicId = marker.LogicId;
            if (rec.HasChassisCompliance && VehicleRigSystem.IsRegistered(marker.LogicId))
            {
                VehicleRigSystem.SetGroundCompliance(
                    marker.LogicId,
                    rec.ChassisHalfLength,
                    rec.ChassisHalfWidth,
                    rec.ChassisJounceMax,
                    rec.ChassisDroopMax,
                    rec.ChassisBellyClearance);
            }
            if (rec.TurretKey != 0 && TurretRigSystem.IsRegistered(rec.TurretKey))
            {
                TurretRigSystem.SetChassisBinding(rec.TurretKey, marker.LogicId, rec.ChassisArchetype);
            }
        }

        private static void HandleArtUndressed(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return;
            }

            int targetId = hitbox.GetInstanceID();
            if (EnemyInstanceByTargetId.TryGetValue(targetId, out string enemyInstanceId))
            {
                EnemyInstanceByTargetId.Remove(targetId);
                PresentationCombatBridge.UnregisterEnemyView(enemyInstanceId);
            }
            if (Bindings.TryGetValue(targetId, out BindingRecord rec))
            {
                ReleaseRecord(rec);
                Bindings.Remove(targetId);
                BuildingBindings.Remove(rec);
                UnitTurretBindings.Remove(rec);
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
            if (rec.SecondaryJointKey != 0)
            {
                ArtSecondaryJointSystem.Unregister(rec.SecondaryJointKey);
                rec.SecondaryJointKey = 0;
            }
            if (rec.HoverLiftedModel != null)
            {
                rec.HoverLiftedModel.localPosition = rec.HoverBaseLocalPos;
                rec.HoverLiftedModel = null;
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
            string siteId = WorldView.ObservedSiteId;
            if (state != null && !string.IsNullOrEmpty(siteId))
            {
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

            if (UnitTurretBindings.Count > 0)
            {
                SyncUnitTurretsFromCombat();
            }
        }

        /// <summary>
        /// 实时同步所有已挂载炮塔（j_turret_yaw）的玩家机体与敌军单位：
        /// 按战斗内核目标/朝向计算相对底盘的局部偏航角、检测开火（NextFireAt/Cycle）驱动炮管后坐与底盘后坐冲量、检测受击触发闪白微抖。
        /// </summary>
        private static void SyncUnitTurretsFromCombat()
        {
            if (!PresentationCombatBridge.TryGetObservedCombatView(out ObservedCombatView combat))
            {
                return;
            }

            bool siteChanged = !string.Equals(_lastUnitTurretSiteId, combat.SiteId, StringComparison.Ordinal);
            bool revChanged = siteChanged || combat.Revision != _lastUnitTurretCombatRev;
            if (revChanged)
            {
                _lastUnitTurretSiteId = combat.SiteId;
                _lastUnitTurretCombatRev = combat.Revision;
                ScratchUnitSlotByTransformId.Clear();
                ScratchUnitSlotByUnitId.Clear();
                int slots = combat.SlotCount;
                for (int i = 0; i < slots; i++)
                {
                    CombatUnitView uv = combat.ViewAt(i);
                    if (!uv.Alive)
                    {
                        continue;
                    }
                    ScratchUnitSlotByUnitId[uv.Id] = i;
                    if (combat.TryGetBoundView(uv.Id, out Transform viewTf) && viewTf != null)
                    {
                        ScratchUnitSlotByTransformId[viewTf.gameObject.GetInstanceID()] = i;
                    }
                }
            }

            bool flashReduced = PresentationAccess.FlashReduction;
            for (int i = UnitTurretBindings.Count - 1; i >= 0; i--)
            {
                BindingRecord rec = UnitTurretBindings[i];
                if (rec == null || rec.TurretKey == 0 || rec.Hitbox == null || !TurretRigSystem.IsRegistered(rec.TurretKey))
                {
                    UnitTurretBindings.RemoveAt(i);
                    continue;
                }

                if (!ScratchUnitSlotByTransformId.TryGetValue(rec.TargetId, out int slot)
                    || slot < 0
                    || slot >= combat.SlotCount)
                {
                    continue;
                }

                CombatUnitView v = combat.ViewAt(slot);
                if (!v.Alive)
                {
                    continue;
                }

                float chassisYawDeg = 0f;
                if (rec.MachineLogicId != 0 && VehicleRigSystem.IsRegistered(rec.MachineLogicId))
                {
                    float rigYaw = VehicleRigSystem.YawDegOf(rec.MachineLogicId);
                    if (!float.IsNaN(rigYaw))
                    {
                        chassisYawDeg = rigYaw;
                    }
                }
                else
                {
                    Vector3 fwd = rec.Hitbox.transform.forward;
                    if (fwd.x * fwd.x + fwd.z * fwd.z > 1e-6f)
                    {
                        chassisYawDeg = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
                    }
                }

                float worldTargetYawDeg = chassisYawDeg;
                bool hasTargetDir = false;
                if (v.CommandTarget > 0
                    && ScratchUnitSlotByUnitId.TryGetValue(v.CommandTarget, out int targetSlot)
                    && targetSlot >= 0
                    && targetSlot < combat.SlotCount)
                {
                    CombatUnitView tv = combat.ViewAt(targetSlot);
                    if (tv.Alive)
                    {
                        float dx = (float)(tv.Position.x - v.Position.x);
                        float dz = (float)(tv.Position.y - v.Position.y);
                        if (dx * dx + dz * dz > 1e-6f)
                        {
                            worldTargetYawDeg = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
                            hasTargetDir = true;
                        }
                    }
                }
                if (!hasTargetDir && (v.Facing.x * v.Facing.x + v.Facing.y * v.Facing.y > 1e-6f))
                {
                    worldTargetYawDeg = Mathf.Atan2(v.Facing.x, v.Facing.y) * Mathf.Rad2Deg;
                }

                float localTargetYawDeg = Mathf.DeltaAngle(chassisYawDeg, worldTargetYawDeg);
                TurretRigSystem.SetInput(rec.TurretKey, combat.Revision, v.Cycle, localTargetYawDeg, 360f, TurretFireArc.Direct, 0f);

                if (rec.HasLastCombatSample && !siteChanged)
                {
                    if (v.NextFireAt > rec.LastNextFireAt + 1e-4)
                    {
                        TurretRigSystem.TriggerFire(rec.TurretKey);
                    }
                    if (v.Health < rec.LastCombatHealth - 1e-3f)
                    {
                        TurretRigSystem.TriggerHit(rec.TurretKey, flashReduced);
                    }
                }

                rec.LastCombatCycle = v.Cycle;
                rec.LastNextFireAt = v.NextFireAt;
                rec.LastCombatHealth = v.Health;
                rec.HasLastCombatSample = true;
            }
        }

        /// <summary>
        /// 按 VehicleDynamicsLabRig 实调尺寸与 9 点柔顺悬挂预算表解析六大玩家底盘参数（零硬编码散落）。
        /// </summary>
        public static void ResolveChassisGroundProfile(
            string lowerName,
            out float halfLength,
            out float halfWidth,
            out float jounceMax,
            out float droopMax,
            out float bellyClearance,
            out float trackHalfWidth)
        {
            if (lowerName != null)
            {
                if (lowerName.Contains("colossus"))
                {
                    halfLength = 1.398f;
                    halfWidth = 1.095f;
                    jounceMax = 0.095f;
                    droopMax = 0.095f;
                    bellyClearance = 0.075f;
                    trackHalfWidth = 0.788f;
                    return;
                }
                if (lowerName.Contains("burrow"))
                {
                    halfLength = 1.253f;
                    halfWidth = 0.769f;
                    jounceMax = 0.068f;
                    droopMax = 0.080f;
                    bellyClearance = 0.065f;
                    trackHalfWidth = 0.587f;
                    return;
                }
                if (lowerName.Contains("hover"))
                {
                    halfLength = 1.575f;
                    halfWidth = 1.240f;
                    jounceMax = 0.140f;
                    droopMax = 0.110f;
                    bellyClearance = 0.100f;
                    trackHalfWidth = 0.560f;
                    return;
                }
                if (lowerName.Contains("legged"))
                {
                    halfLength = 1.395f;
                    halfWidth = 1.640f;
                    jounceMax = 0.150f;
                    droopMax = 0.150f;
                    bellyClearance = 0.140f;
                    trackHalfWidth = 0.560f;
                    return;
                }
                if (lowerName.Contains("track") || lowerName.Contains("erc_003"))
                {
                    halfLength = 0.975f;
                    halfWidth = 0.761f;
                    jounceMax = 0.085f;
                    droopMax = 0.085f;
                    bellyClearance = 0.070f;
                    trackHalfWidth = 0.613f;
                    return;
                }
            }

            // 默认轮式（erc_001 / erc_002 / chassis_wheel）
            halfLength = 0.900f;
            halfWidth = 0.755f;
            jounceMax = 0.155f;
            droopMax = 0.160f;
            bellyClearance = 0.110f;
            trackHalfWidth = 0.560f;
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

        private static void EnsureBuildingLookup(BuildingRecord[] records)
        {
            if (ReferenceEquals(records, _cachedBuildingRecordsRef) && records.Length == _cachedBuildingRecordsLen)
            {
                return;
            }
            _cachedBuildingRecordsRef = records;
            _cachedBuildingRecordsLen = records.Length;
            CachedBuildingByLocalKey.Clear();
            for (int i = 0; i < records.Length; i++)
            {
                BuildingRecord b = records[i];
                if (b == null || string.IsNullOrEmpty(b.BuildingId))
                {
                    continue;
                }
                if (!CachedBuildingByLocalKey.ContainsKey(b.BuildingId))
                {
                    CachedBuildingByLocalKey[b.BuildingId] = b;
                }
                int colon = b.BuildingId.LastIndexOf(':');
                if (colon >= 0 && colon + 1 < b.BuildingId.Length)
                {
                    string suffix = b.BuildingId.Substring(colon + 1);
                    if (!CachedBuildingByLocalKey.ContainsKey(suffix))
                    {
                        CachedBuildingByLocalKey[suffix] = b;
                    }
                }
            }
        }

        private static BuildingWorkState ResolveBuildingWorkState(string localKey, CampaignState state = null)
        {
            state ??= CampaignSession.Current;
            BuildingRecord[] records = state?.BuildingRecords;
            if (string.IsNullOrEmpty(localKey) || records == null || records.Length == 0)
            {
                return BuildingWorkState.Running;
            }

            EnsureBuildingLookup(records);
            if (CachedBuildingByLocalKey.TryGetValue(localKey, out BuildingRecord b) && b != null)
            {
                bool activelyRunning = b.PowerState == BuildingPowerState.Powered
                                       && b.ConstructionState == BuildingConstructionState.Operational;
                if (activelyRunning && ProductionService.TryGet(b.BuildingId, out ProductionService.Producer p))
                {
                    activelyRunning = p.State == ProdState.Working;
                }
                return BuildingWorkAnimSystem.MapState(b.ConstructionState, b.PowerState, activelyRunning);
            }

            return BuildingWorkState.Running;
        }

        private static void InspectLocomotionNodes(
            Transform root,
            out bool hasTrackNodes,
            out bool hasWheelNodes,
            out bool hasDrillNodes,
            out bool hasThrusterOrRotorNodes,
            out bool hasQuadrupedLegNodes)
        {
            hasTrackNodes = false;
            hasWheelNodes = false;
            hasDrillNodes = false;
            hasThrusterOrRotorNodes = false;
            hasQuadrupedLegNodes = false;
            if (root == null)
            {
                return;
            }

            bool isHexapod = LeggedIkGaitSystem.HasValidHexapodRig(root);
            ScratchInspectTransforms.Clear();
            root.GetComponentsInChildren(true, ScratchInspectTransforms);
            for (int i = 0; i < ScratchInspectTransforms.Count; i++)
            {
                Transform t = ScratchInspectTransforms[i];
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

                if (!isHexapod && QuadrupedLegLocomotionDriver.IsQuadrupedLegJointName(t.name))
                {
                    hasQuadrupedLegNodes = true;
                }
            }
            ScratchInspectTransforms.Clear();
        }

        private static void CollectClaimedLocomotionJoints(
            Transform root,
            HashSet<Transform> claimed,
            bool tracks = false,
            bool wheels = false,
            bool drillsRotorsThrusters = false,
            bool legs = false)
        {
            if (root == null || claimed == null)
            {
                return;
            }

            ScratchInspectTransforms.Clear();
            root.GetComponentsInChildren(true, ScratchInspectTransforms);
            for (int i = 0; i < ScratchInspectTransforms.Count; i++)
            {
                Transform t = ScratchInspectTransforms[i];
                if (t == null || t == root)
                {
                    continue;
                }

                string n = t.name;
                if (!n.StartsWith("j_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (tracks && n.StartsWith("j_track", StringComparison.OrdinalIgnoreCase))
                {
                    claimed.Add(t);
                }
                else if (wheels && n.IndexOf("wheel", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    claimed.Add(t);
                }
                else if (drillsRotorsThrusters
                         && (n.IndexOf("drill", StringComparison.OrdinalIgnoreCase) >= 0
                             || n.IndexOf("cutter", StringComparison.OrdinalIgnoreCase) >= 0
                             || n.IndexOf("auger", StringComparison.OrdinalIgnoreCase) >= 0
                             || n.IndexOf("rotor", StringComparison.OrdinalIgnoreCase) >= 0
                             || n.IndexOf("thruster", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    claimed.Add(t);
                }
                else if (legs && n.StartsWith("j_leg_", StringComparison.OrdinalIgnoreCase))
                {
                    claimed.Add(t);
                }
            }
            ScratchInspectTransforms.Clear();
        }

        private static void CollectPrimaryTurretJoints(Transform root, HashSet<Transform> claimed)
        {
            if (root == null || claimed == null)
            {
                return;
            }

            ScratchInspectTransforms.Clear();
            root.GetComponentsInChildren(true, ScratchInspectTransforms);
            for (int i = 0; i < ScratchInspectTransforms.Count; i++)
            {
                Transform t = ScratchInspectTransforms[i];
                if (t == null || t == root)
                {
                    continue;
                }

                string n = t.name;
                if (string.Equals(n, "j_turret_yaw", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, "j_turret_pitch", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, "j_gun_pitch", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, "p_turret", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, "p_gun", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("j_barrel_slide", StringComparison.OrdinalIgnoreCase))
                {
                    claimed.Add(t);
                }
            }
            ScratchInspectTransforms.Clear();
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
