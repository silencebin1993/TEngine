using System;
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.View.Presentation.Building;
using GameLogic.View.Presentation.Vehicle;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 正式美术资产运行时驱动自动桥接：
    /// 当 <see cref="ArtViewFactory"/> 将正式 3D Prefab 装配至实体命中盒时，按对应功能开关自动接入：
    /// - 建筑 → <see cref="BuildingWorkAnimSystem"/>（旋转/往复/开合关节 + PBR 自发光状态）
    /// - 炮塔与机甲武器头 → <see cref="TurretRigSystem"/>（平滑偏航、俯仰、炮管后坐、底盘冲量）
    /// - 载具与敌方单位 → <see cref="LocomotionDriverModule"/>（轮式滚动转向、履带差速、悬浮掘进、六足 4 材质 PBR VAT）
    /// 卸除/关开关/切区时严格成对注销，不改动任何游戏玩法或状态哈希。
    /// </summary>
    public static class FormalArtRuntimeBridge
    {
        private struct BindingRecord
        {
            public string BuildingKey;
            public int TurretKey;
            public int LocomotionKey;
            public GameObject VatOverlayGo;
        }

        private static readonly Dictionary<int, BindingRecord> Bindings = new Dictionary<int, BindingRecord>(64);
        private static bool _installed;

        public static int ActiveBindingCount => Bindings.Count;

        public static void Install()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            ArtViewFactory.OnArtDressed += HandleArtDressed;
            ArtViewFactory.OnArtUndressed += HandleArtUndressed;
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
            ClearAllBindings();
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
            }

            var rec = new BindingRecord();
            bool anyBound = false;
            Transform anchor = handle.transform;
            string assetId = handle.AssetId ?? string.Empty;

            if (string.Equals(kind, "building", StringComparison.OrdinalIgnoreCase))
            {
                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.BldAnimId))
                {
                    string bldKey = $"art_bld_{targetId}";
                    int parts = BuildingWorkAnimSystem.Register(bldKey, anchor, BuildingWorkState.Running);
                    if (parts > 0 || BuildingWorkAnimSystem.TryGetState(bldKey, out _))
                    {
                        rec.BuildingKey = bldKey;
                        anyBound = true;
                    }
                }
            }
            else if (string.Equals(kind, "turret", StringComparison.OrdinalIgnoreCase))
            {
                if (PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.TurretRigId))
                {
                    int tKey = unchecked((int)(0x40000000u | ((uint)targetId & 0x3FFFFFFFu)));
                    TurretRigSystem.Register(tKey, anchor, TurretFireArc.Direct, 0, VehicleArchetype.Fixed, handle);
                    rec.TurretKey = tKey;
                    anyBound = true;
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
                    if (lower.Contains("legged"))
                    {
                        if (TryAttachLeggedVatOverlay(anchor, logicKey, out GameObject vatGo, out Renderer vatRenderer))
                        {
                            LocomotionDriverModule.ActiveInstance.RegisterLeggedVat(
                                logicKey,
                                vatRenderer,
                                LeggedVatDriver.DeterministicPhase(logicKey),
                                usingMergedVat: true);
                            rec.LocomotionKey = logicKey;
                            rec.VatOverlayGo = vatGo;
                            anyBound = true;
                        }
                    }
                    else if (lower.Contains("wheel") || lower.Contains("caravan"))
                    {
                        LocomotionDriverModule.ActiveInstance.RegisterWheeled(logicKey, anchor);
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                    }
                    else if (lower.Contains("track"))
                    {
                        LocomotionDriverModule.ActiveInstance.RegisterTracked(logicKey, anchor);
                        rec.LocomotionKey = logicKey;
                        anyBound = true;
                    }
                    else if (lower.Contains("hover") || lower.Contains("burrow") || lower.Contains("drone") || lower.Contains("worm"))
                    {
                        bool enableHover = lower.Contains("hover") || lower.Contains("drone");
                        LocomotionDriverModule.ActiveInstance.RegisterHoverBurrow(logicKey, anchor, null, enableHover);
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
            }
        }

        private static void ReleaseRecord(in BindingRecord rec)
        {
            if (!string.IsNullOrEmpty(rec.BuildingKey))
            {
                BuildingWorkAnimSystem.Unregister(rec.BuildingKey);
            }
            if (rec.TurretKey != 0)
            {
                TurretRigSystem.Unregister(rec.TurretKey);
            }
            if (rec.LocomotionKey != 0)
            {
                LocomotionDriverModule.ActiveInstance?.Unregister(rec.LocomotionKey);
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
        private static bool TryAttachLeggedVatOverlay(Transform anchor, int logicKey, out GameObject overlayGo, out Renderer vatRenderer)
        {
            overlayGo = null;
            vatRenderer = null;

#if UNITY_EDITOR
            Mesh merged = UnityEditor.AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
            if (merged == null || merged.subMeshCount != LeggedVatDriver.ExpectedSubMeshCount)
            {
                return false;
            }

            var mats = new Material[LeggedVatDriver.VatMaterialAssetPaths.Length];
            for (int i = 0; i < mats.Length; i++)
            {
                mats[i] = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(LeggedVatDriver.VatMaterialAssetPaths[i]);
                if (mats[i] == null)
                {
                    return false;
                }
            }

            Transform baseModel = anchor.childCount > 0 ? anchor.GetChild(0) : null;
            if (baseModel == null)
            {
                return false;
            }

            // 仅隐藏原生机身和 18 条腿节静态渲染器，不触碰挂在 skt_weapon / skt_mod_* 下的武器模块渲染器
            MeshRenderer[] renderers = baseModel.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null)
                {
                    continue;
                }
                string n = mr.gameObject.name;
                if (string.Equals(n, "p_hull", StringComparison.Ordinal)
                    || n.StartsWith("p_leg_", StringComparison.Ordinal))
                {
                    mr.enabled = false;
                }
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
                UnityEngine.Object.DestroyImmediate(overlayGo);
                overlayGo = null;
                return false;
            }

            vatRenderer = vatMr;
            return true;
#else
            return false;
#endif
        }
    }
}
