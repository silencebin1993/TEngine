using System;
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Campaign;
using GameLogic.View.Presentation.Art;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.View.Presentation.Building
{
    /// <summary>
    /// 正式 3D 建筑施工虚影 / 损坏 / 断电视觉状态辅助器（零材质克隆泄漏）：
    /// - 规划中/施工中（ghost=true）：全 MeshRenderer 切换共享工程蓝青半透明材质，并用共享静态 MPB 按施工进度调节亮度与透明度。
    /// - 完工（Operational）：调用 ArtInstanceHandle.RestoreOriginalMaterials() 完整还原 PBR 原材质与原始阴影模式。
    /// - 损坏/禁用/断电/欠电：通过共享静态 MPB 叠加温和的焦暗/警示/暗淡色调（不破坏原贴图），恢复正常时清除 MPB。
    /// </summary>
    public static class BuildingArtStateHelper
    {
        private enum VisualStateKind : byte
        {
            None = 0,
            HealthyPbr = 1,
            Ghost = 2,
            Damaged = 3,
            Disabled = 4,
            Unpowered = 5,
            Brownout = 6,
        }

        private sealed class TrackedEntry
        {
            public ArtInstanceHandle Handle;
            public VisualStateKind Kind;
            public int QuantizedFraction;
            public bool Cvd;
            public Dictionary<MeshRenderer, ShadowCastingMode> SavedShadows;
        }

        private static readonly Color GhostStartColor = new Color(0.18f, 0.56f, 0.92f, 0.24f);
        private static readonly Color GhostEndColor = new Color(0.40f, 0.88f, 1.00f, 0.54f);
        private static readonly Color DamagedTint = new Color(0.62f, 0.50f, 0.48f, 1f);
        private static readonly Color DamagedEmission = new Color(0.35f, 0.07f, 0.03f, 1f);
        private static readonly Color DamagedTintCvd = new Color(0.74f, 0.58f, 0.40f, 1f);
        private static readonly Color DamagedEmissionCvd = new Color(0.38f, 0.22f, 0.04f, 1f);
        private static readonly Color DisabledTint = new Color(0.68f, 0.70f, 0.74f, 1f);
        private static readonly Color UnpoweredTint = new Color(0.72f, 0.76f, 0.85f, 1f);
        private static readonly Color BrownoutTint = new Color(0.88f, 0.82f, 0.68f, 1f);

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");

        private static readonly Dictionary<int, TrackedEntry> Tracked = new Dictionary<int, TrackedEntry>(32);
        private static readonly Dictionary<int, Material[]> GhostMatArrayCache = new Dictionary<int, Material[]>(4);
        private static readonly List<MeshRenderer> ScratchRenderers = new List<MeshRenderer>(16);

        private static Material _sharedGhostMaterial;
        private static MaterialPropertyBlock _sharedMpb;
        private static bool _undressedHooked;

        public static int TrackedCount => Tracked.Count;
        public static bool HasSharedGhostMaterial => _sharedGhostMaterial != null;

        public static void ApplyBuildingState(
            GameObject hitbox,
            BuildingRecord building,
            bool isGhost,
            float ghostFraction,
            bool isConsumer = false)
        {
            if (hitbox == null || building == null)
            {
                return;
            }

            if (!ArtViewFactory.TryGetHandle(hitbox, out ArtInstanceHandle handle) || handle == null || !handle.HasActiveArt)
            {
                return;
            }

            // 保护推荐建造位贴地网格（非 3D 建筑模型）
            if (string.Equals(handle.ContentId, "env_build_site", StringComparison.Ordinal))
            {
                return;
            }

            HookUndressedEvent();

            int targetId = hitbox.GetInstanceID();
            bool cvd = PresentationAccess.ColorblindSafeIcons;
            int qFrac = Mathf.RoundToInt(Mathf.Clamp01(ghostFraction) * 64f);
            VisualStateKind nextKind = ResolveStateKind(building, isGhost, isConsumer);

            if (Tracked.TryGetValue(targetId, out TrackedEntry existing) && ReferenceEquals(existing.Handle, handle))
            {
                if (existing.Kind == nextKind && existing.Cvd == cvd
                    && (nextKind != VisualStateKind.Ghost || existing.QuantizedFraction == qFrac))
                {
                    return;
                }
            }
            else
            {
                existing = new TrackedEntry
                {
                    Handle = handle,
                    Kind = VisualStateKind.None,
                    QuantizedFraction = -1,
                    Cvd = cvd,
                };
                Tracked[targetId] = existing;
            }

            bool wasGhost = existing.Kind == VisualStateKind.Ghost;
            if (nextKind == VisualStateKind.Ghost)
            {
                ApplyGhost(handle, existing, Mathf.Clamp01(ghostFraction), applyMaterial: !wasGhost);
            }
            else
            {
                if (wasGhost)
                {
                    handle.RestoreOriginalMaterials();
                    RestoreShadowModes(existing);
                }
                ApplyOperationalFeedback(handle, nextKind, cvd);
            }

            existing.Kind = nextKind;
            existing.QuantizedFraction = qFrac;
            existing.Cvd = cvd;
        }

        public static void Clean() => Reset();

        public static void Reset()
        {
            UnhookUndressedEvent();

            foreach (KeyValuePair<int, TrackedEntry> kv in Tracked)
            {
                TrackedEntry entry = kv.Value;
                if (entry?.Handle == null)
                {
                    continue;
                }

                if (entry.Kind == VisualStateKind.Ghost)
                {
                    entry.Handle.RestoreOriginalMaterials();
                    RestoreShadowModes(entry);
                }
                ClearPropertyBlocks(entry.Handle);
            }

            Tracked.Clear();
            GhostMatArrayCache.Clear();

            if (_sharedGhostMaterial != null)
            {
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(_sharedGhostMaterial);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(_sharedGhostMaterial);
                }
                _sharedGhostMaterial = null;
            }
        }

        private static VisualStateKind ResolveStateKind(BuildingRecord building, bool isGhost, bool isConsumer)
        {
            if (isGhost)
            {
                return VisualStateKind.Ghost;
            }

            if (building.ConstructionState == BuildingConstructionState.Damaged
                || building.ConstructionState == BuildingConstructionState.Destroyed)
            {
                return VisualStateKind.Damaged;
            }

            if (building.ConstructionState == BuildingConstructionState.Disabled)
            {
                return VisualStateKind.Disabled;
            }

            if (building.ConstructionState == BuildingConstructionState.Operational && isConsumer)
            {
                if (building.PowerState == BuildingPowerState.Unpowered)
                {
                    return VisualStateKind.Unpowered;
                }
                if (building.PowerState == BuildingPowerState.Brownout)
                {
                    return VisualStateKind.Brownout;
                }
            }

            return VisualStateKind.HealthyPbr;
        }

        private static void ApplyGhost(ArtInstanceHandle handle, TrackedEntry entry, float fraction, bool applyMaterial)
        {
            EnsureGhostMaterial();
            EnsureMpb();

            Color ghostColor = Color.Lerp(GhostStartColor, GhostEndColor, fraction);
            _sharedMpb.Clear();
            _sharedMpb.SetColor(BaseColorId, ghostColor);
            _sharedMpb.SetColor(ColorId, ghostColor);

            if (applyMaterial && entry.SavedShadows == null)
            {
                entry.SavedShadows = new Dictionary<MeshRenderer, ShadowCastingMode>(8);
            }

            CollectTargetRenderers(handle, ScratchRenderers);
            for (int i = 0; i < ScratchRenderers.Count; i++)
            {
                MeshRenderer mr = ScratchRenderers[i];
                if (mr == null)
                {
                    continue;
                }

                if (applyMaterial)
                {
                    int matCount = GetOriginalMaterialSlotCount(handle, mr);
                    mr.sharedMaterials = GetGhostMaterialArray(matCount);
                    if (entry.SavedShadows != null && !entry.SavedShadows.ContainsKey(mr))
                    {
                        entry.SavedShadows[mr] = mr.shadowCastingMode;
                    }
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                }

                mr.SetPropertyBlock(_sharedMpb);
            }
            ScratchRenderers.Clear();
        }

        private static void ApplyOperationalFeedback(ArtInstanceHandle handle, VisualStateKind kind, bool cvd)
        {
            CollectTargetRenderers(handle, ScratchRenderers);

            if (kind == VisualStateKind.HealthyPbr)
            {
                for (int i = 0; i < ScratchRenderers.Count; i++)
                {
                    MeshRenderer mr = ScratchRenderers[i];
                    if (mr != null)
                    {
                        mr.SetPropertyBlock(null);
                    }
                }
                ScratchRenderers.Clear();
                return;
            }

            EnsureMpb();
            _sharedMpb.Clear();
            switch (kind)
            {
                case VisualStateKind.Damaged:
                    Color dTint = cvd ? DamagedTintCvd : DamagedTint;
                    Color dEmit = cvd ? DamagedEmissionCvd : DamagedEmission;
                    _sharedMpb.SetColor(BaseColorId, dTint);
                    _sharedMpb.SetColor(ColorId, dTint);
                    _sharedMpb.SetColor(EmissionColorId, dEmit);
                    break;

                case VisualStateKind.Disabled:
                    _sharedMpb.SetColor(BaseColorId, DisabledTint);
                    _sharedMpb.SetColor(ColorId, DisabledTint);
                    break;

                case VisualStateKind.Unpowered:
                    _sharedMpb.SetColor(BaseColorId, UnpoweredTint);
                    _sharedMpb.SetColor(ColorId, UnpoweredTint);
                    break;

                case VisualStateKind.Brownout:
                    _sharedMpb.SetColor(BaseColorId, BrownoutTint);
                    _sharedMpb.SetColor(ColorId, BrownoutTint);
                    break;
            }

            for (int i = 0; i < ScratchRenderers.Count; i++)
            {
                MeshRenderer mr = ScratchRenderers[i];
                if (mr != null)
                {
                    mr.SetPropertyBlock(_sharedMpb);
                }
            }
            ScratchRenderers.Clear();
        }

        private static void CollectTargetRenderers(ArtInstanceHandle handle, List<MeshRenderer> output)
        {
            output.Clear();
            if (handle == null)
            {
                return;
            }

            IReadOnlyDictionary<MeshRenderer, Material[]> snapshot = handle.OriginalSharedMaterials;
            if (snapshot != null && snapshot.Count > 0)
            {
                foreach (MeshRenderer mr in snapshot.Keys)
                {
                    if (mr != null)
                    {
                        output.Add(mr);
                    }
                }
                return;
            }

            handle.GetComponentsInChildren(true, output);
        }

        private static int GetOriginalMaterialSlotCount(ArtInstanceHandle handle, MeshRenderer mr)
        {
            if (handle.OriginalSharedMaterials != null
                && handle.OriginalSharedMaterials.TryGetValue(mr, out Material[] mats)
                && mats != null
                && mats.Length > 0)
            {
                return mats.Length;
            }

            Material[] current = mr.sharedMaterials;
            return current != null && current.Length > 0 ? current.Length : 1;
        }

        private static void RestoreShadowModes(TrackedEntry entry)
        {
            if (entry?.SavedShadows == null)
            {
                return;
            }

            foreach (KeyValuePair<MeshRenderer, ShadowCastingMode> kv in entry.SavedShadows)
            {
                if (kv.Key != null)
                {
                    kv.Key.shadowCastingMode = kv.Value;
                }
            }
            entry.SavedShadows.Clear();
        }

        private static void ClearPropertyBlocks(ArtInstanceHandle handle)
        {
            if (handle == null)
            {
                return;
            }

            CollectTargetRenderers(handle, ScratchRenderers);
            for (int i = 0; i < ScratchRenderers.Count; i++)
            {
                MeshRenderer mr = ScratchRenderers[i];
                if (mr != null)
                {
                    mr.SetPropertyBlock(null);
                }
            }
            ScratchRenderers.Clear();
        }

        private static Material EnsureGhostMaterial()
        {
            if (_sharedGhostMaterial != null)
            {
                return _sharedGhostMaterial;
            }

            Shader shader = PresentationMaterials.FindSoftParticleShader();
            var mat = new Material(shader)
            {
                name = "PL_BuildingConstructionGhost",
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                renderQueue = (int)RenderQueue.Transparent + 1,
            };
            if (mat.HasProperty(BaseMapId))
            {
                mat.SetTexture(BaseMapId, Texture2D.whiteTexture);
            }
            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, GhostStartColor);
            }
            if (mat.HasProperty(ColorId))
            {
                mat.SetColor(ColorId, GhostStartColor);
            }
            if (mat.HasProperty(SrcBlendId))
            {
                mat.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
            }
            if (mat.HasProperty(DstBlendId))
            {
                mat.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
            }

            _sharedGhostMaterial = mat;
            return _sharedGhostMaterial;
        }

        private static Material[] GetGhostMaterialArray(int slotCount)
        {
            int count = Mathf.Max(1, slotCount);
            if (GhostMatArrayCache.TryGetValue(count, out Material[] cached) && cached != null && cached[0] == _sharedGhostMaterial)
            {
                return cached;
            }

            var arr = new Material[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = _sharedGhostMaterial;
            }
            GhostMatArrayCache[count] = arr;
            return arr;
        }

        private static void EnsureMpb()
        {
            _sharedMpb ??= new MaterialPropertyBlock();
        }

        private static void HookUndressedEvent()
        {
            if (_undressedHooked)
            {
                return;
            }
            _undressedHooked = true;
            ArtViewFactory.OnArtUndressed += HandleArtUndressed;
        }

        private static void UnhookUndressedEvent()
        {
            if (!_undressedHooked)
            {
                return;
            }
            _undressedHooked = false;
            ArtViewFactory.OnArtUndressed -= HandleArtUndressed;
        }

        private static void HandleArtUndressed(GameObject hitbox)
        {
            if (hitbox == null)
            {
                return;
            }
            int id = hitbox.GetInstanceID();
            if (!Tracked.TryGetValue(id, out TrackedEntry entry))
            {
                return;
            }
            Tracked.Remove(id);
            if (entry?.Handle != null)
            {
                if (entry.Kind == VisualStateKind.Ghost)
                {
                    entry.Handle.RestoreOriginalMaterials();
                    RestoreShadowModes(entry);
                }
                ClearPropertyBlocks(entry.Handle);
            }
        }
    }
}
