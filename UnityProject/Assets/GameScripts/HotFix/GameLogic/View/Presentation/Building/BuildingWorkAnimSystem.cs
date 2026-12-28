using System;
using System.Collections.Generic;
using BinGames.Presentation;
using GameLogic.Campaign;
using UnityEngine;

namespace GameLogic.View.Presentation.Building
{
    public enum BuildingWorkState
    {
        Powered = 0,
        Running = 1,
        Brownout = 2,
        Unpowered = 3,
        Damaged = 4,
    }

    public enum BuildingAnimPartKind
    {
        None = 0,
        Rotate = 1,
        Reciprocate = 2,
        Aperture = 3,
    }

    /// <summary>
    /// M4 building &amp; logistics work animation driver.
    /// Automatically classifies child joints/parts by generic naming rules:
    /// - Rotate: fan, rotor, radar, mixer, turbine, spinner
    /// - Reciprocate: piston, stamp, pump, hammer, pile, press
    /// - Aperture: door, hatch, gate, petal, mast, shutter
    /// Drives emissive cores exclusively via a single shared static <see cref="MaterialPropertyBlock"/>
    /// (zero cloned materials).
    /// </summary>
    public static class BuildingWorkAnimSystem
    {
        public const float DefaultRotateDegPerSec = 140f;
        public const float DefaultReciprocateAmplitude = 0.14f;
        public const float DefaultReciprocateSpeedRad = 5.0f;
        public const float DefaultApertureOffsetY = 0.35f;
        public const float DefaultApertureHingeDeg = 55f;
        public const float DefaultApertureLerpSpeed = 5.0f;

        private static readonly string[] RotateTokens =
        {
            "fan", "rotor", "radar", "mixer", "turbine", "spinner",
            "_spin", "crown", "emitter", "agitator", "carousel", "purifier", "dish", "gimbal", "harmonic",
        };
        private static readonly string[] ReciprocateTokens =
        {
            "piston", "stamp", "pump", "hammer", "pile", "press",
            "gantry", "crane", "carriage", "bridge", "_slide",
        };
        private static readonly string[] ApertureTokens =
        {
            "door", "hatch", "gate", "petal", "mast", "shutter",
            "_fold", "clamp", "pylon", "tower",
        };
        private static readonly string[] EmissiveTokens = { "glow", "core", "emiss", "lamp", "light", "beacon", "coil", "indicator" };

        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int EmissionMapId = Shader.PropertyToID("_EmissionMap");

        private static MaterialPropertyBlock _sharedMpb;

        private struct AnimatedPart
        {
            public Transform Target;
            public BuildingAnimPartKind Kind;
            public Vector3 BaseLocalPos;
            public Quaternion BaseLocalRot;
            public Vector3 Axis;
            public bool UseHingeRotation;
            public float Speed;
            public float Amplitude;
            public float Phase;
            public float AngleDeg;
        }

        private sealed class BuildingEntry
        {
            public string Key;
            public Transform Root;
            public BuildingWorkState State;
            public float ApertureOpen;
            public float EmissivePhase;
            public Color LastEmissionColor;
            public AnimatedPart[] Parts;
            public Renderer[] EmissiveRenderers;
        }

        private static readonly List<BuildingEntry> Entries = new List<BuildingEntry>(32);
        private static readonly Dictionary<string, int> IndexOfKey = new Dictionary<string, int>(32, StringComparer.Ordinal);
        private static readonly List<AnimatedPart> ScratchParts = new List<AnimatedPart>(16);
        private static readonly List<Renderer> ScratchRenderers = new List<Renderer>(8);
        private static readonly List<Transform> ScratchTransforms = new List<Transform>(64);
        private static readonly List<Renderer> ScratchAllRenderers = new List<Renderer>(32);

        public static bool IsEnabled { get; internal set; }
        public static int RegisteredCount => Entries.Count;
        public static int TotalWriteCount { get; private set; }

        /// <summary>Classifies a transform name into Rotate, Reciprocate, Aperture, or None.</summary>
        public static BuildingAnimPartKind ClassifyPartName(string partName)
        {
            if (string.IsNullOrEmpty(partName) || partName.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
            {
                return BuildingAnimPartKind.None;
            }
            // Aperture 关键词优先（如 j_door_l_slide、j_petal_00_fold 归入开合件而非滑动/旋转件）
            if (ContainsAnyIgnoreCase(partName, ApertureTokens))
            {
                return BuildingAnimPartKind.Aperture;
            }
            if (ContainsAnyIgnoreCase(partName, RotateTokens))
            {
                return BuildingAnimPartKind.Rotate;
            }
            if (ContainsAnyIgnoreCase(partName, ReciprocateTokens))
            {
                return BuildingAnimPartKind.Reciprocate;
            }
            if (ContainsIgnoreCase(partName, "_pitch"))
            {
                return BuildingAnimPartKind.Aperture;
            }
            return BuildingAnimPartKind.None;
        }

        /// <summary>Maps campaign building construction and power states to <see cref="BuildingWorkState"/>.</summary>
        public static BuildingWorkState MapState(BuildingConstructionState construction, BuildingPowerState power, bool activelyRunning = false)
        {
            if (construction == BuildingConstructionState.Damaged
                || construction == BuildingConstructionState.Disabled
                || construction == BuildingConstructionState.Destroyed)
            {
                return BuildingWorkState.Damaged;
            }
            if (power == BuildingPowerState.Brownout)
            {
                return BuildingWorkState.Brownout;
            }
            if (power == BuildingPowerState.Unpowered || construction != BuildingConstructionState.Operational)
            {
                return BuildingWorkState.Unpowered;
            }
            return activelyRunning ? BuildingWorkState.Running : BuildingWorkState.Powered;
        }

        /// <summary>Registers a building root and auto-discovers animated parts and emissive renderers.</summary>
        public static int Register(
            string key,
            Transform root,
            BuildingWorkState initialState = BuildingWorkState.Powered,
            Renderer[] emissiveRenderersOverride = null)
        {
            if (string.IsNullOrEmpty(key) || root == null)
            {
                return 0;
            }

            Unregister(key);

            ScratchParts.Clear();
            ScratchTransforms.Clear();
            root.GetComponentsInChildren(true, ScratchTransforms);

            var matchedSet = new HashSet<Transform>();
            for (int i = 0; i < ScratchTransforms.Count; i++)
            {
                Transform t = ScratchTransforms[i];
                if (t == null || t == root)
                {
                    continue;
                }
                if (ClassifyPartName(t.name) != BuildingAnimPartKind.None)
                {
                    matchedSet.Add(t);
                }
            }

            int partIdx = 0;
            for (int i = 0; i < ScratchTransforms.Count; i++)
            {
                Transform t = ScratchTransforms[i];
                if (t == null || t == root || !matchedSet.Contains(t))
                {
                    continue;
                }

                // 若父关节已在动画清单中（如 j_press_slide -> p_press、j_petal_00_fold -> p_petal_00、j_fan_spin -> p_cooling_fan），
                // 仅驱动父关节，杜绝父子叠加造成双倍位移或撕裂。
                bool hasAnimatedAncestor = false;
                Transform p = t.parent;
                while (p != null && p != root)
                {
                    if (matchedSet.Contains(p))
                    {
                        hasAnimatedAncestor = true;
                        break;
                    }
                    p = p.parent;
                }
                if (hasAnimatedAncestor)
                {
                    continue;
                }

                BuildingAnimPartKind kind = ClassifyPartName(t.name);

                Vector3 axis = Vector3.up;
                bool useHinge = false;
                float speed = DefaultRotateDegPerSec;
                float amplitude = DefaultReciprocateAmplitude;
                if (kind == BuildingAnimPartKind.Rotate)
                {
                    axis = (ContainsIgnoreCase(t.name, "fan") || ContainsIgnoreCase(t.name, "turbine"))
                        ? Vector3.up
                        : Vector3.up;
                    if (ContainsIgnoreCase(t.name, "j_fan_rotor"))
                    {
                        axis = Vector3.forward;
                    }
                    speed = DefaultRotateDegPerSec;
                }
                else if (kind == BuildingAnimPartKind.Reciprocate)
                {
                    axis = Vector3.up;
                    speed = DefaultReciprocateSpeedRad;
                    amplitude = DefaultReciprocateAmplitude;
                }
                else if (kind == BuildingAnimPartKind.Aperture)
                {
                    useHinge = ContainsIgnoreCase(t.name, "petal")
                               || ContainsIgnoreCase(t.name, "mast")
                               || ContainsIgnoreCase(t.name, "_fold")
                               || ContainsIgnoreCase(t.name, "_pitch");
                    axis = useHinge ? Vector3.right : Vector3.up;
                    amplitude = useHinge ? DefaultApertureHingeDeg : DefaultApertureOffsetY;
                    speed = DefaultApertureLerpSpeed;
                }

                ScratchParts.Add(new AnimatedPart
                {
                    Target = t,
                    Kind = kind,
                    BaseLocalPos = t.localPosition,
                    BaseLocalRot = t.localRotation,
                    Axis = axis,
                    UseHingeRotation = useHinge,
                    Speed = speed,
                    Amplitude = amplitude,
                    Phase = partIdx * 0.85f,
                    AngleDeg = 0f,
                });
                partIdx++;
            }

            Renderer[] emissiveRenderers;
            if (emissiveRenderersOverride != null)
            {
                emissiveRenderers = emissiveRenderersOverride;
            }
            else
            {
                ScratchRenderers.Clear();
                ScratchAllRenderers.Clear();
                root.GetComponentsInChildren(true, ScratchAllRenderers);
                for (int i = 0; i < ScratchAllRenderers.Count; i++)
                {
                    Renderer r = ScratchAllRenderers[i];
                    if (r != null && ContainsAnyIgnoreCase(r.gameObject.name, EmissiveTokens))
                    {
                        ScratchRenderers.Add(r);
                    }
                }
                // 正式建筑 Prefab 若无独立发光子节点，自动绑定带 _EmissionMap 或 _EMISSION 的正式 PBR 渲染器
                if (ScratchRenderers.Count == 0)
                {
                    for (int i = 0; i < ScratchAllRenderers.Count; i++)
                    {
                        Renderer r = ScratchAllRenderers[i];
                        Material mat = r != null ? r.sharedMaterial : null;
                        if (mat != null && (mat.IsKeywordEnabled("_EMISSION")
                            || (mat.HasProperty(EmissionMapId) && mat.GetTexture(EmissionMapId) != null)))
                        {
                            ScratchRenderers.Add(r);
                        }
                    }
                }
                emissiveRenderers = ScratchRenderers.Count > 0 ? ScratchRenderers.ToArray() : Array.Empty<Renderer>();
            }

            var entry = new BuildingEntry
            {
                Key = key,
                Root = root,
                State = initialState,
                ApertureOpen = TargetApertureFor(initialState),
                EmissivePhase = 0f,
                LastEmissionColor = EvaluateBaseEmission(initialState),
                Parts = ScratchParts.Count > 0 ? ScratchParts.ToArray() : Array.Empty<AnimatedPart>(),
                EmissiveRenderers = emissiveRenderers,
            };

            int slot = Entries.Count;
            Entries.Add(entry);
            IndexOfKey[key] = slot;

            if (IsEnabled)
            {
                ApplyEmissive(entry, entry.LastEmissionColor);
            }

            return entry.Parts.Length;
        }

        public static void Unregister(string key)
        {
            if (string.IsNullOrEmpty(key) || !IndexOfKey.TryGetValue(key, out int idx))
            {
                return;
            }

            BuildingEntry removed = Entries[idx];
            RestoreEntry(removed);
            int last = Entries.Count - 1;
            if (idx != last)
            {
                BuildingEntry tail = Entries[last];
                Entries[idx] = tail;
                IndexOfKey[tail.Key] = idx;
            }
            Entries.RemoveAt(last);
            IndexOfKey.Remove(key);
        }

        public static bool SetState(string key, BuildingWorkState state)
        {
            if (string.IsNullOrEmpty(key) || !IndexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }
            BuildingEntry entry = Entries[idx];
            entry.State = state;
            if (IsEnabled)
            {
                Color c = EvaluateEmissionColor(state, entry.EmissivePhase);
                entry.LastEmissionColor = c;
                ApplyEmissive(entry, c);
            }
            return true;
        }

        public static bool TryGetState(string key, out BuildingWorkState state)
        {
            if (!string.IsNullOrEmpty(key) && IndexOfKey.TryGetValue(key, out int idx))
            {
                state = Entries[idx].State;
                return true;
            }
            state = BuildingWorkState.Unpowered;
            return false;
        }

        public static bool TryGetLastEmissionColor(string key, out Color color)
        {
            if (!string.IsNullOrEmpty(key) && IndexOfKey.TryGetValue(key, out int idx))
            {
                color = Entries[idx].LastEmissionColor;
                return true;
            }
            color = Color.black;
            return false;
        }

        public static int PartCountOf(string key, BuildingAnimPartKind kind = BuildingAnimPartKind.None)
        {
            if (string.IsNullOrEmpty(key) || !IndexOfKey.TryGetValue(key, out int idx))
            {
                return 0;
            }
            AnimatedPart[] parts = Entries[idx].Parts;
            if (kind == BuildingAnimPartKind.None)
            {
                return parts.Length;
            }
            int n = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Kind == kind)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>Advances all registered building animations (zero GC, zero write when disabled or empty).</summary>
        public static void Tick(float dt)
        {
            if (!IsEnabled || Entries.Count == 0 || dt <= 0f)
            {
                return;
            }

            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                BuildingEntry entry = Entries[i];
                if (entry.Root == null)
                {
                    Unregister(entry.Key);
                    continue;
                }

                float speedMul = SpeedMultiplierFor(entry.State);
                float targetOpen = TargetApertureFor(entry.State);
                entry.ApertureOpen = Mathf.MoveTowards(entry.ApertureOpen, targetOpen, DefaultApertureLerpSpeed * dt);
                entry.EmissivePhase += dt;

                AnimatedPart[] parts = entry.Parts;
                for (int p = 0; p < parts.Length; p++)
                {
                    ref AnimatedPart part = ref parts[p];
                    if (part.Target == null)
                    {
                        continue;
                    }

                    switch (part.Kind)
                    {
                        case BuildingAnimPartKind.Rotate:
                            part.AngleDeg = Mathf.Repeat(part.AngleDeg + part.Speed * speedMul * dt, 360f);
                            part.Target.localRotation = part.BaseLocalRot * Quaternion.AngleAxis(part.AngleDeg, part.Axis);
                            TotalWriteCount++;
                            break;

                        case BuildingAnimPartKind.Reciprocate:
                            part.Phase += part.Speed * speedMul * dt;
                            float offset = Mathf.Sin(part.Phase) * part.Amplitude;
                            part.Target.localPosition = part.BaseLocalPos + part.Axis * offset;
                            TotalWriteCount++;
                            break;

                        case BuildingAnimPartKind.Aperture:
                            if (part.UseHingeRotation)
                            {
                                part.Target.localRotation = part.BaseLocalRot * Quaternion.AngleAxis(entry.ApertureOpen * part.Amplitude, part.Axis);
                            }
                            else
                            {
                                part.Target.localPosition = part.BaseLocalPos + part.Axis * (entry.ApertureOpen * part.Amplitude);
                            }
                            TotalWriteCount++;
                            break;
                    }
                }

                Color emission = EvaluateEmissionColor(entry.State, entry.EmissivePhase);
                if (entry.EmissiveRenderers.Length > 0 && emission != entry.LastEmissionColor)
                {
                    entry.LastEmissionColor = emission;
                    ApplyEmissive(entry, emission);
                }
                else
                {
                    entry.LastEmissionColor = emission;
                }
            }
        }

        public static void RestoreAll()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                RestoreEntry(Entries[i]);
            }
        }

        public static void Clear()
        {
            RestoreAll();
            Entries.Clear();
            IndexOfKey.Clear();
        }

        public static void ResetStatsForTests()
        {
            TotalWriteCount = 0;
        }

        public static Color EvaluateBaseEmission(BuildingWorkState state)
        {
            switch (state)
            {
                case BuildingWorkState.Running:
                    return new Color(0.45f, 1.35f, 1.55f, 1f);
                case BuildingWorkState.Powered:
                    return new Color(0.20f, 0.72f, 0.85f, 1f);
                case BuildingWorkState.Brownout:
                    return new Color(0.65f, 0.40f, 0.08f, 1f);
                case BuildingWorkState.Damaged:
                    return new Color(1.20f, 0.16f, 0.10f, 1f);
                default:
                    return new Color(0.02f, 0.02f, 0.03f, 1f);
            }
        }

        private static Color EvaluateEmissionColor(BuildingWorkState state, float phase)
        {
            Color baseColor = EvaluateBaseEmission(state);
            float pulse = 1f;
            if (state == BuildingWorkState.Running)
            {
                pulse = 0.90f + 0.10f * Mathf.Sin(phase * 3.5f);
            }
            else if (state == BuildingWorkState.Brownout)
            {
                pulse = 0.55f + 0.45f * Mathf.Abs(Mathf.Sin(phase * 6.5f));
            }
            else if (state == BuildingWorkState.Damaged)
            {
                pulse = 0.30f + 0.70f * Mathf.Abs(Mathf.Sin(phase * 9.0f));
            }
            return new Color(baseColor.r * pulse, baseColor.g * pulse, baseColor.b * pulse, 1f);
        }

        private static float SpeedMultiplierFor(BuildingWorkState state)
        {
            switch (state)
            {
                case BuildingWorkState.Running: return 1.0f;
                case BuildingWorkState.Powered: return 0.35f;
                case BuildingWorkState.Brownout: return 0.25f;
                case BuildingWorkState.Damaged: return 0.15f;
                default: return 0.0f;
            }
        }

        private static float TargetApertureFor(BuildingWorkState state)
        {
            switch (state)
            {
                case BuildingWorkState.Running:
                case BuildingWorkState.Powered:
                    return 1.0f;
                case BuildingWorkState.Brownout:
                    return 0.35f;
                default:
                    return 0.0f;
            }
        }

        private static void ApplyEmissive(BuildingEntry entry, Color emission)
        {
            Renderer[] renderers = entry.EmissiveRenderers;
            if (renderers == null || renderers.Length == 0)
            {
                return;
            }
            if (_sharedMpb == null)
            {
                _sharedMpb = new MaterialPropertyBlock();
            }
            Color baseTint = new Color(
                Mathf.Clamp01(0.15f + emission.r * 0.55f),
                Mathf.Clamp01(0.15f + emission.g * 0.55f),
                Mathf.Clamp01(0.18f + emission.b * 0.55f),
                1f);

            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null)
                {
                    continue;
                }
                Material sm = r.sharedMaterial;
                bool hasAlbedoMap = sm != null && sm.HasProperty(BaseMapId) && sm.GetTexture(BaseMapId) != null;
                r.GetPropertyBlock(_sharedMpb);
                _sharedMpb.SetColor(EmissionColorId, emission);
                // 仅对无贴图纯色指示球改 _BaseColor，绝不覆写正式 2K PBR 建筑材质的 _BaseColor（保持装甲原色）
                if (!hasAlbedoMap)
                {
                    _sharedMpb.SetColor(BaseColorId, baseTint);
                }
                r.SetPropertyBlock(_sharedMpb);
                TotalWriteCount++;
            }
        }

        private static void RestoreEntry(BuildingEntry entry)
        {
            if (entry == null)
            {
                return;
            }
            AnimatedPart[] parts = entry.Parts;
            if (parts != null)
            {
                for (int i = 0; i < parts.Length; i++)
                {
                    Transform t = parts[i].Target;
                    if (t != null)
                    {
                        t.localPosition = parts[i].BaseLocalPos;
                        t.localRotation = parts[i].BaseLocalRot;
                    }
                }
            }
            Renderer[] renderers = entry.EmissiveRenderers;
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

        private static bool ContainsAnyIgnoreCase(string text, string[] tokens)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                if (ContainsIgnoreCase(text, tokens[i]))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsIgnoreCase(string text, string token)
        {
            return text.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>
    /// PresentationHost module for M4 building work animations (feature switch: <see cref="PresentationFeatureRegistry.BldAnimId"/>).
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class BuildingWorkAnimModule : IPresentationModule
    {
        /// <summary>可选只读状态同步钩子（由 FormalArtRuntimeBridge 安装，用于将真实建筑的通电/欠电/损坏状态同步至工作动效）。</summary>
        public static Action OnBeforeTick;

        public string Id => PresentationFeatureRegistry.BldAnimId;

        public void OnEnable()
        {
            BuildingWorkAnimSystem.IsEnabled = true;
            Machine.BuildingStatusPresenter.Install();
        }

        public void OnDisable()
        {
            BuildingWorkAnimSystem.IsEnabled = false;
            BuildingWorkAnimSystem.RestoreAll();
            Machine.BuildingStatusPresenter.Uninstall();
        }

        public void Rebuild(RebuildReason reason)
        {
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                BuildingWorkAnimSystem.Clear();
                Machine.BuildingStatusPresenter.Clear();
            }
            else if (!BuildingWorkAnimSystem.IsEnabled)
            {
                BuildingWorkAnimSystem.RestoreAll();
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (!BuildingWorkAnimSystem.IsEnabled)
            {
                return;
            }
            float ortho = frame.Camera != null && frame.Camera.orthographic ? frame.Camera.orthographicSize : 25f;
            Machine.BuildingStatusPresenter.Tick(frame.GameDt, ortho, frame.Paused);
            if (frame.Paused || frame.GameDt <= 0f)
            {
                return;
            }
            if (frame.InWorld && BuildingWorkAnimSystem.RegisteredCount > 0)
            {
                OnBeforeTick?.Invoke();
            }
            BuildingWorkAnimSystem.Tick(frame.GameDt);
        }
    }
}
