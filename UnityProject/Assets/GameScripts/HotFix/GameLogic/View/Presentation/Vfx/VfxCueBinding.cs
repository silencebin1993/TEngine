// M4 / PL-VFX-01 / PL-VFX-02 Complete 63-prefab VFX binding table and zero-GC FeedbackCues bridge.
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign.Feedback;
using GameLogic.Settings;
using GameLogic.View.Presentation.Art;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameLogic.View.Presentation.Vfx
{
    /// <summary>Procedural fallback recipe IDs (above the 63 prefab buckets, still within VfxPool.MaxBuckets = 128).</summary>
    public enum ProceduralVfxRecipe
    {
        Spark = 64,
        Ring = 65,
        Burst = 66,
        Beam = 67,
        WarningCircle = 68,
        WarningLine = 69,
        SteamPuff = 70,
        WeatherOverlay = 71,
        SignalPulse = 72,
    }

    /// <summary>Binding specification for a single FeedbackCueId.</summary>
    public readonly struct VfxCueSpec
    {
        public readonly string PrefabName;
        public readonly int RecipeId;
        public readonly ProceduralVfxRecipe FallbackRecipe;
        public readonly VfxPriority Priority;
        public readonly float Scale;
        public readonly float Duration;
        public readonly float HeightOffset;
        public readonly bool FlatOnGround;
        public readonly bool Valid;

        public VfxCueSpec(
            string prefabName,
            int recipeId,
            ProceduralVfxRecipe fallbackRecipe,
            VfxPriority priority,
            float scale,
            float duration,
            float heightOffset = 0.06f,
            bool flatOnGround = false)
        {
            PrefabName = prefabName;
            RecipeId = recipeId;
            FallbackRecipe = fallbackRecipe;
            Priority = priority;
            Scale = scale;
            Duration = duration;
            HeightOffset = heightOffset;
            FlatOnGround = flatOnGround;
            Valid = true;
        }
    }

    /// <summary>
    /// Binding table connecting all 63 formal URP prefabs under Assets/GameRes/Raw/Effects/vfx_*
    /// to FeedbackCueId, reaction/status/signal/warning/weather/carrier/logistics keys, and the
    /// unified zero-GC <see cref="VfxPool"/>. Never touches legacy FeatureArtVfxPool.
    /// </summary>
    public static class VfxCueBinding
    {
        public const int ExpectedPrefabCount = 63;

        /// <summary>Complete sorted catalog of all 63 vfx_* prefab names under Assets/GameRes/Raw/Effects/.</summary>
        public static readonly string[] AllPrefabNames =
        {
            "vfx_attack_explosion",
            "vfx_attack_fuse_trace",
            "vfx_attack_hit",
            "vfx_attack_muzzle",
            "vfx_attack_overheat",
            "vfx_carrier_area",
            "vfx_carrier_beam",
            "vfx_carrier_drone",
            "vfx_carrier_field",
            "vfx_carrier_heavy",
            "vfx_carrier_melee",
            "vfx_carrier_projectile",
            "vfx_carrier_repair",
            "vfx_logistics_block_marker",
            "vfx_logistics_frozen",
            "vfx_logistics_leak",
            "vfx_reaction_acid_burn",
            "vfx_reaction_annihilate",
            "vfx_reaction_brittle",
            "vfx_reaction_cement",
            "vfx_reaction_chain_rust",
            "vfx_reaction_circuit_fuse",
            "vfx_reaction_deflagrate",
            "vfx_reaction_dissolve",
            "vfx_reaction_electrolysis",
            "vfx_reaction_fuel_blast",
            "vfx_reaction_insulate",
            "vfx_reaction_marked_hop",
            "vfx_reaction_molten_overload",
            "vfx_reaction_short_circuit",
            "vfx_reaction_silt",
            "vfx_reaction_steam",
            "vfx_reaction_sticky",
            "vfx_reaction_thermal_shock",
            "vfx_reaction_vitrify",
            "vfx_signal_blackout",
            "vfx_signal_coverage",
            "vfx_signal_disconnect",
            "vfx_signal_ghost_capture",
            "vfx_signal_hop",
            "vfx_signal_leave",
            "vfx_signal_recapture",
            "vfx_signal_root_capture",
            "vfx_signal_uplink",
            "vfx_status_acid",
            "vfx_status_burning",
            "vfx_status_charged",
            "vfx_status_deflect",
            "vfx_status_execute",
            "vfx_status_frozen",
            "vfx_status_magnetized",
            "vfx_status_oiled",
            "vfx_status_reclaim",
            "vfx_status_shocked",
            "vfx_status_slow",
            "vfx_status_wet",
            "vfx_warning_ground",
            "vfx_warning_line",
            "vfx_warning_orbital",
            "vfx_warning_worm",
            "vfx_weather_acid_rain",
            "vfx_weather_cold_wave",
            "vfx_weather_sandstorm",
        };

        private static readonly Dictionary<string, int> PrefabToRecipeId = BuildPrefabIndex();
        private static readonly VfxCueSpec[] CueSpecs = BuildCueSpecs();
        private static readonly bool[] ClaimedMoments = new bool[(int)FeedbackCueId.Max];

        private static readonly Dictionary<string, GameObject> LoadedPrefabs =
            new Dictionary<string, GameObject>(ExpectedPrefabCount, StringComparer.Ordinal);
        private static readonly HashSet<string> SourceOwnedPrefabs =
            new HashSet<string>(ExpectedPrefabCount, StringComparer.Ordinal);
        private static readonly HashSet<string> InFlightPrefabs =
            new HashSet<string>(16, StringComparer.Ordinal);

        private static readonly Dictionary<string, string> ReactionPrefabs = BuildReactionMap();
        private static readonly Dictionary<string, string> StatusPrefabs = BuildStatusMap();
        private static readonly Dictionary<string, string> SignalPrefabs = BuildSignalMap();
        private static readonly Dictionary<string, string> WarningPrefabs = BuildWarningMap();
        private static readonly Dictionary<string, string> WeatherPrefabs = BuildWeatherMap();
        private static readonly Dictionary<string, string> CarrierPrefabs = BuildCarrierMap();
        private static readonly Dictionary<string, string> LogisticsPrefabs = BuildLogisticsMap();

        private const int MaxPooledPerBucket = 32;
        private const int ActiveMapSize = 1024; // 2 的幂，开放寻址零 GC 查找
        private const int ActiveMapMask = ActiveMapSize - 1;
        private const string PoolRootName = "[VfxPool]";
        private static readonly int FlashAlphaScalePropId = Shader.PropertyToID("_FlashAlphaScale");
        private static readonly MaterialPropertyBlock SharedFlashMpb = new MaterialPropertyBlock();

        private readonly struct FlashLightSpec
        {
            public readonly Color Color;
            public readonly float Intensity;
            public readonly float Range;
            public readonly float Duration;
            public readonly int Priority;
            public readonly float HeightOffset;
            public readonly bool Enabled;

            public FlashLightSpec(Color color, float intensity, float range, float duration, int priority, float heightOffset)
            {
                Color = color;
                Intensity = intensity;
                Range = range;
                Duration = duration;
                Priority = priority;
                HeightOffset = heightOffset;
                Enabled = true;
            }
        }

        private static readonly FlashLightSpec[] FlashLightByRecipe = BuildFlashLightTable();

        private sealed class VisualNode
        {
            public int RecipeId;
            public GameObject Go;
            public Transform Transform;
            public ParticleSystem[] Systems;
            public Renderer[] FlashScaleRenderers;
            public ParticleSystemGradientMode[] ColorModes;
            public Color[] BaseColorMin;
            public Color[] BaseColorMax;
            public Gradient[] WorkGradMin;
            public Gradient[] WorkGradMax;
            public GradientAlphaKey[][] BaseAlphaKeysMin;
            public GradientAlphaKey[][] BaseAlphaKeysMax;
            public GradientAlphaKey[][] WorkAlphaKeysMin;
            public GradientAlphaKey[][] WorkAlphaKeysMax;
            public float LastAppliedAlphaScale;
            public bool InUse;
        }

        private static readonly GameObject[] LoadedPrefabsById = new GameObject[ExpectedPrefabCount];
        private static readonly VisualNode[][] BucketFreeStacks = CreateBucketFreeStacks();
        private static readonly int[] BucketFreeCounts = new int[ExpectedPrefabCount];
        private static readonly int[] BucketCreatedCounts = new int[ExpectedPrefabCount];

        private static readonly int[] ActiveMapHandles = new int[ActiveMapSize];
        private static readonly VisualNode[] ActiveMapNodes = new VisualNode[ActiveMapSize];
        private static readonly List<VisualNode> AllCreatedNodes = new List<VisualNode>(64);
        private static GameObject _vfxRoot;
        private static int _activeVisualCount;

        private static int _loadGeneration = 1;
        private static bool _installed;

        /// <summary>True when PL VFX hooks are currently bound to FeedbackCues and FeedbackVfxPresenter.</summary>
        public static bool IsBound { get; private set; }

        /// <summary>Number of unique FeedbackCueId entries mapped to formal VFX specs.</summary>
        public static int MappedCueCount { get; private set; }

        /// <summary>Number of cached prefab references currently held (released to 0 on Unbind/Rebuild).</summary>
        public static int LoadedPrefabCount => LoadedPrefabs.Count;

        /// <summary>当前正在场景中激活播放的正式 URP 粒子实例数（用于自动化验证与防残留检查）。</summary>
        public static int ActiveVisualCount => _activeVisualCount;

        /// <summary>是否启用正式粒子预制体实例化（运行期默认 true；无头微基准测试可按需保持 true 以走池复用）。</summary>
        public static bool VisualPlaybackEnabled { get; set; } = true;

        /// <summary>Optional read-only diagnostic counter of moments routed into VfxPool via OnLocatedCue.</summary>
        public static int RoutedCueCount { get; private set; }

        /// <summary>Installs lifecycle hooks on VfxPoolModule. Safe to call multiple times.</summary>
        public static void Install()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            VfxPoolModule.OnModuleEnabled = Bind;
            VfxPoolModule.OnModuleDisabled = Unbind;
            VfxPoolModule.OnModuleRebuild = HandleRebuild;
        }

        /// <summary>Binds FeedbackCues.OnLocatedCue, FeedbackVfxPresenter.IsClaimedByPL, and VfxPool visual lifecycle hooks.</summary>
        public static void Bind()
        {
            if (IsBound)
            {
                return;
            }

            IsBound = true;
            Array.Clear(ClaimedMoments, 0, ClaimedMoments.Length);
            for (int i = 1; i < CueSpecs.Length; i++)
            {
                if (CueSpecs[i].Valid)
                {
                    ClaimedMoments[i] = true;
                }
            }

            FeedbackCues.OnLocatedCue = HandleLocatedCue;
            FeedbackVfxPresenter.IsClaimedByPL = IsCueClaimed;
            VfxPool.OnSpawned = HandlePoolSpawned;
            VfxPool.OnDespawned = HandlePoolDespawned;
            VfxPool.OnCleared = HandlePoolCleared;

            if (Application.isPlaying)
            {
                PreloadAllPrefabsAsync().Forget();
            }
        }

        /// <summary>Unbinds all hooks, clears VfxPool, destroys pooled visuals, clears claimed flags, and releases all loaded prefab references.</summary>
        public static void Unbind()
        {
            IsBound = false;
            FeedbackCues.OnLocatedCue = null;
            FeedbackVfxPresenter.IsClaimedByPL = null;
            if (VfxPool.OnSpawned == HandlePoolSpawned) VfxPool.OnSpawned = null;
            if (VfxPool.OnDespawned == HandlePoolDespawned) VfxPool.OnDespawned = null;
            if (VfxPool.OnCleared == HandlePoolCleared) VfxPool.OnCleared = null;
            Array.Clear(ClaimedMoments, 0, ClaimedMoments.Length);
            VfxPool.Clear();
            TransientExplosionLightPool.Clear();
            DestroyAllVisualNodes();
            ReleaseAllPrefabs();
        }

        /// <summary>O(1) zero-GC check used by FeedbackVfxPresenter.IsClaimedByPL to avoid double rendering.</summary>
        public static bool IsCueClaimed(FeedbackCueId cue)
        {
            if (!IsBound)
            {
                return false;
            }
            int idx = (int)cue;
            return idx > 0 && idx < ClaimedMoments.Length && ClaimedMoments[idx];
        }

        /// <summary>Direct read access to ClaimedMoments flag for a cue (for validators/diagnostics).</summary>
        public static bool IsMomentInClaimedTable(FeedbackCueId cue)
        {
            int idx = (int)cue;
            return idx > 0 && idx < ClaimedMoments.Length && ClaimedMoments[idx];
        }

        /// <summary>Applies accessibility flash reduction: alpha * 0.45, amplitude * 0.70.</summary>
        public static void ApplyFlashReduction(bool flashReduced, float alpha, float amplitude, out float outAlpha, out float outAmplitude)
        {
            if (flashReduced)
            {
                outAlpha = alpha * VfxPool.FlashReducedAlphaScale;
                outAmplitude = amplitude * VfxPool.FlashReducedAmplitudeScale;
            }
            else
            {
                outAlpha = alpha;
                outAmplitude = amplitude;
            }
        }

        /// <summary>Looks up the VfxCueSpec for a given FeedbackCueId.</summary>
        public static bool TryGetSpec(FeedbackCueId cue, out VfxCueSpec spec)
        {
            int idx = (int)cue;
            if (idx > 0 && idx < CueSpecs.Length && CueSpecs[idx].Valid)
            {
                spec = CueSpecs[idx];
                return true;
            }
            spec = default;
            return false;
        }

        /// <summary>Resolves a prefab name (exact vfx_*) to its bucket recipe ID [0..62].</summary>
        public static bool TryGetRecipeId(string prefabName, out int recipeId)
        {
            if (!string.IsNullOrEmpty(prefabName) && PrefabToRecipeId.TryGetValue(prefabName, out recipeId))
            {
                return true;
            }
            recipeId = (int)ProceduralVfxRecipe.Spark;
            return false;
        }

        /// <summary>Resolves a recipe ID back to a prefab name when in [0..62].</summary>
        public static string GetPrefabName(int recipeId)
        {
            return recipeId >= 0 && recipeId < AllPrefabNames.Length ? AllPrefabNames[recipeId] : null;
        }

        /// <summary>Resolves a recipe ID for a prefab name, or returns the supplied procedural fallback recipe ID.</summary>
        public static int ResolveRecipeOrFallback(string prefabName, ProceduralVfxRecipe fallback)
        {
            if (!string.IsNullOrEmpty(prefabName) && PrefabToRecipeId.TryGetValue(prefabName, out int recipeId))
            {
                return recipeId;
            }
            return (int)fallback;
        }

        /// <summary>Spawns a named formal prefab cue directly into VfxPool (falls back to procedural bucket if unmapped).</summary>
        public static int SpawnByPrefab(string prefabName, VfxPriority priority, Vector3 worldPos, float scale = 1f, float duration = 0.5f,
            ProceduralVfxRecipe fallback = ProceduralVfxRecipe.Burst, bool? flashReducedOverride = null)
        {
            int recipeId = ResolveRecipeOrFallback(prefabName, fallback);
            bool reduced = flashReducedOverride ?? PresentationAccess.FlashReduction;
            return VfxPool.Spawn(recipeId, priority, worldPos, scale, duration, reduced);
        }

        /// <summary>Spawns a FeedbackCueId directly into VfxPool with zero allocation.</summary>
        public static int SpawnForCue(FeedbackCueId cue, Vector3 worldPos, bool? flashReducedOverride = null)
        {
            if (!TryGetSpec(cue, out VfxCueSpec spec))
            {
                return -1;
            }
            bool reduced = flashReducedOverride ?? PresentationAccess.FlashReduction;
            Vector3 pos = new Vector3(worldPos.x, worldPos.y + spec.HeightOffset, worldPos.z);
            return VfxPool.Spawn(spec.RecipeId, spec.Priority, pos, spec.Scale, spec.Duration, reduced);
        }

        public static bool TryGetPrefabForCue(FeedbackCueId cue, out string prefabName)
        {
            if (TryGetSpec(cue, out VfxCueSpec spec))
            {
                prefabName = spec.PrefabName;
                return true;
            }
            prefabName = null;
            return false;
        }

        public static bool TryGetPrefabForReaction(string key, out string prefabName)
            => LookupMap(ReactionPrefabs, key, out prefabName);

        public static bool TryGetPrefabForStatus(string key, out string prefabName)
            => LookupMap(StatusPrefabs, key, out prefabName);

        public static bool TryGetPrefabForSignal(string key, out string prefabName)
            => LookupMap(SignalPrefabs, key, out prefabName);

        public static bool TryGetPrefabForWarning(string key, out string prefabName)
            => LookupMap(WarningPrefabs, key, out prefabName);

        public static bool TryGetPrefabForWeather(string key, out string prefabName)
            => LookupMap(WeatherPrefabs, key, out prefabName);

        public static bool TryGetPrefabForCarrier(string key, out string prefabName)
            => LookupMap(CarrierPrefabs, key, out prefabName);

        public static bool TryGetPrefabForLogistics(string key, out string prefabName)
            => LookupMap(LogisticsPrefabs, key, out prefabName);

        /// <summary>Returns cached prefab if already loaded; returns null otherwise (caller uses procedural fallback).</summary>
        public static GameObject GetCachedPrefab(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName))
            {
                return null;
            }
            return LoadedPrefabs.TryGetValue(prefabName, out GameObject go) ? go : null;
        }

        /// <summary>Asynchronously loads and caches a formal vfx_* prefab via ArtViewFactory.ActiveSource.</summary>
        public static async UniTask<GameObject> PreloadPrefabAsync(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName) || !PrefabToRecipeId.ContainsKey(prefabName))
            {
                return null;
            }
            if (LoadedPrefabs.TryGetValue(prefabName, out GameObject cached) && cached != null)
            {
                return cached;
            }
            if (!InFlightPrefabs.Add(prefabName))
            {
                return null;
            }

            int gen = _loadGeneration;
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            GameObject loaded = null;
            try
            {
                loaded = await source.LoadPrefabAsync(prefabName);
            }
            catch (Exception)
            {
                loaded = null;
            }
            finally
            {
                if (gen == _loadGeneration)
                {
                    InFlightPrefabs.Remove(prefabName);
                }
            }

            if (loaded == null)
            {
                return null;
            }
            if (gen != _loadGeneration)
            {
                source.Release(loaded);
                return null;
            }
            if (LoadedPrefabs.TryGetValue(prefabName, out GameObject existing) && existing != null)
            {
                source.Release(loaded);
                return existing;
            }

            LoadedPrefabs[prefabName] = loaded;
            SourceOwnedPrefabs.Add(prefabName);
            if (PrefabToRecipeId.TryGetValue(prefabName, out int rid) && rid >= 0 && rid < ExpectedPrefabCount)
            {
                LoadedPrefabsById[rid] = loaded;
            }
            return loaded;
        }

        /// <summary>异步预加载全部 63 个正式 vfx_* 预制体，杜绝真实游戏运行期首次触发特效因尚未加载而静默丢失。</summary>
        public static async UniTask PreloadAllPrefabsAsync()
        {
            int gen = _loadGeneration;
            for (int i = 0; i < AllPrefabNames.Length; i++)
            {
                if (gen != _loadGeneration || !IsBound)
                {
                    return;
                }
                await PreloadPrefabAsync(AllPrefabNames[i]);
            }
        }

        /// <summary>Releases all cached prefab references back to ArtViewFactory.ActiveSource.</summary>
        public static void ReleaseAllPrefabs()
        {
            _loadGeneration++;
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            foreach (KeyValuePair<string, GameObject> kv in LoadedPrefabs)
            {
                if (kv.Value != null && SourceOwnedPrefabs.Contains(kv.Key))
                {
                    source.Release(kv.Value);
                }
            }
            LoadedPrefabs.Clear();
            SourceOwnedPrefabs.Clear();
            InFlightPrefabs.Clear();
            Array.Clear(LoadedPrefabsById, 0, LoadedPrefabsById.Length);
        }

        /// <summary>读取指定激活池句柄下首个粒子发射器当前 startColor 的 min/max Alpha（供自动化无障碍降闪实测）。</summary>
        public static bool TryInspectActiveVisualAlpha(int handle, out float minAlpha, out float maxAlpha)
        {
            minAlpha = 0f;
            maxAlpha = 0f;
            if (handle <= 0)
            {
                return false;
            }
            int idx = handle & ActiveMapMask;
            for (int probe = 0; probe < ActiveMapSize; probe++)
            {
                int slot = (idx + probe) & ActiveMapMask;
                int existing = ActiveMapHandles[slot];
                if (existing == 0)
                {
                    return false;
                }
                if (existing == handle)
                {
                    VisualNode node = ActiveMapNodes[slot];
                    if (node?.Systems == null || node.Systems.Length == 0 || node.Systems[0] == null)
                    {
                        return false;
                    }
                    ParticleSystem.MinMaxGradient sc = node.Systems[0].main.startColor;
                    switch (sc.mode)
                    {
                        case ParticleSystemGradientMode.Color:
                            minAlpha = maxAlpha = sc.color.a;
                            return true;
                        case ParticleSystemGradientMode.TwoColors:
                            minAlpha = sc.colorMin.a;
                            maxAlpha = sc.colorMax.a;
                            return true;
                        case ParticleSystemGradientMode.Gradient:
                            minAlpha = maxAlpha = sc.gradient != null && sc.gradient.alphaKeys.Length > 0 ? sc.gradient.alphaKeys[0].alpha : 1f;
                            return true;
                        case ParticleSystemGradientMode.TwoGradients:
                            minAlpha = sc.gradientMin != null && sc.gradientMin.alphaKeys.Length > 0 ? sc.gradientMin.alphaKeys[0].alpha : 1f;
                            maxAlpha = sc.gradientMax != null && sc.gradientMax.alphaKeys.Length > 0 ? sc.gradientMax.alphaKeys[0].alpha : 1f;
                            return true;
                        default:
                            return false;
                    }
                }
            }
            return false;
        }

        /// <summary>非 Play 离屏验证/截帧时推进当前所有激活粒子系统的模拟时间。</summary>
        public static void SimulateActiveParticles(float dt)
        {
            if (dt <= 0f || _activeVisualCount <= 0)
            {
                return;
            }
            for (int i = 0; i < ActiveMapSize; i++)
            {
                VisualNode node = ActiveMapNodes[i];
                if (node == null || !node.InUse || node.Systems == null)
                {
                    continue;
                }
                for (int s = 0; s < node.Systems.Length; s++)
                {
                    ParticleSystem ps = node.Systems[s];
                    if (ps != null)
                    {
                        ps.Simulate(dt, false, false, true);
                    }
                }
            }
        }

        /// <summary>Resets diagnostic counters and clears pool/bindings for isolated unit tests.</summary>
        public static void ResetForTests()
        {
            Unbind();
            VfxPool.ResetStats();
            RoutedCueCount = 0;
        }

        private static void HandleRebuild(RebuildReason reason)
        {
            VfxPool.Clear();
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                DestroyAllVisualNodes();
                ReleaseAllPrefabs();
            }
        }

        private static VisualNode[][] CreateBucketFreeStacks()
        {
            var stacks = new VisualNode[ExpectedPrefabCount][];
            for (int i = 0; i < ExpectedPrefabCount; i++)
            {
                stacks[i] = new VisualNode[MaxPooledPerBucket];
            }
            return stacks;
        }

        private static Transform EnsurePoolRoot()
        {
            if (_vfxRoot == null)
            {
                _vfxRoot = new GameObject(PoolRootName);
                _vfxRoot.transform.SetParent(PresentationHost.Root, false);
                if (!Application.isPlaying)
                {
                    _vfxRoot.hideFlags = HideFlags.DontSave;
                }
            }
            return _vfxRoot.transform;
        }

        private static void HandlePoolSpawned(in VfxInstance instance)
        {
            if (!VisualPlaybackEnabled)
            {
                return;
            }
            int rid = instance.RecipeId;
            if (rid < 0 || rid >= ExpectedPrefabCount)
            {
                return;
            }

            VisualNode node = AcquireNode(rid);
            if (node == null || node.Go == null)
            {
                return;
            }

            node.InUse = true;
            node.Transform.position = ViewOrigin.ToView(instance.Position);
            float scale = instance.Scale > 0.01f ? instance.Scale : 1f;
            node.Transform.localScale = new Vector3(scale, scale, scale);
            ApplyNodeFlashScale(node, instance.AlphaScale);
            if (!node.Go.activeSelf)
            {
                node.Go.SetActive(true);
            }
            if (node.Systems != null)
            {
                for (int i = 0; i < node.Systems.Length; i++)
                {
                    ParticleSystem ps = node.Systems[i];
                    if (ps != null)
                    {
                        ps.Clear(false);
                        ps.Play(false);
                    }
                }
            }

            if (InsertActiveHandle(instance.Handle, node))
            {
                _activeVisualCount++;
                TrySpawnFlashLight(rid, node.Transform.position, scale, instance.AlphaScale);
            }
            else
            {
                ReturnNodeToFreeStack(node);
            }
        }

        private static void HandlePoolDespawned(in VfxInstance instance)
        {
            if (_activeVisualCount <= 0)
            {
                return;
            }
            if (RemoveActiveHandle(instance.Handle, out VisualNode node))
            {
                _activeVisualCount = Mathf.Max(0, _activeVisualCount - 1);
                ReturnNodeToFreeStack(node);
            }
        }

        private static void HandlePoolCleared()
        {
            TransientExplosionLightPool.Clear();
            if (_activeVisualCount <= 0)
            {
                return;
            }
            for (int i = 0; i < ActiveMapSize; i++)
            {
                VisualNode node = ActiveMapNodes[i];
                if (node != null)
                {
                    ActiveMapHandles[i] = 0;
                    ActiveMapNodes[i] = null;
                    ReturnNodeToFreeStack(node);
                }
            }
            _activeVisualCount = 0;
        }

        private static VisualNode AcquireNode(int recipeId)
        {
            int freeCount = BucketFreeCounts[recipeId];
            if (freeCount > 0)
            {
                VisualNode reused = BucketFreeStacks[recipeId][--freeCount];
                BucketFreeStacks[recipeId][freeCount] = null;
                BucketFreeCounts[recipeId] = freeCount;
                if (reused != null && reused.Go != null)
                {
                    return reused;
                }
            }

            if (BucketCreatedCounts[recipeId] >= MaxPooledPerBucket)
            {
                return null;
            }

            GameObject prefab = LoadedPrefabsById[recipeId];
            if (prefab == null)
            {
                string prefabName = AllPrefabNames[recipeId];
#if UNITY_EDITOR
                if (!Application.isPlaying)
                {
                    // 编辑态同步加载（63 个正式 VFX 均位于 Raw/Effects/<prefabName>/<prefabName>.prefab 子目录，兼容平铺路径兜底）
                    string nestedPath = $"Assets/GameRes/Raw/Effects/{prefabName}/{prefabName}.prefab";
                    prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(nestedPath);
                    if (prefab == null)
                    {
                        string flatPath = $"Assets/GameRes/Raw/Effects/{prefabName}.prefab";
                        prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(flatPath);
                    }
                    if (prefab != null)
                    {
                        LoadedPrefabsById[recipeId] = prefab;
                        LoadedPrefabs[prefabName] = prefab;
                    }
                }
#endif
                if (prefab == null)
                {
                    PreloadPrefabAsync(prefabName).Forget();
                    return null;
                }
            }

            Transform root = EnsurePoolRoot();
            GameObject inst = Object.Instantiate(prefab, root, false);
            inst.name = $"{AllPrefabNames[recipeId]}_{BucketCreatedCounts[recipeId]}";
            if (!Application.isPlaying)
            {
                Transform[] all = inst.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    all[i].gameObject.hideFlags = HideFlags.DontSave;
                }
            }

            ParticleSystem[] systems = inst.GetComponentsInChildren<ParticleSystem>(true);
            int sysCount = systems.Length;
            var colorModes = new ParticleSystemGradientMode[sysCount];
            var baseMin = new Color[sysCount];
            var baseMax = new Color[sysCount];
            var workGradMin = new Gradient[sysCount];
            var workGradMax = new Gradient[sysCount];
            var baseKeysMin = new GradientAlphaKey[sysCount][];
            var baseKeysMax = new GradientAlphaKey[sysCount][];
            var workKeysMin = new GradientAlphaKey[sysCount][];
            var workKeysMax = new GradientAlphaKey[sysCount][];

            for (int i = 0; i < sysCount; i++)
            {
                ParticleSystem.MainModule main = systems[i].main;
                main.stopAction = ParticleSystemStopAction.None;
                ParticleSystem.MinMaxGradient sc = main.startColor;
                colorModes[i] = sc.mode;
                switch (sc.mode)
                {
                    case ParticleSystemGradientMode.Color:
                        baseMax[i] = sc.color;
                        break;
                    case ParticleSystemGradientMode.TwoColors:
                        baseMin[i] = sc.colorMin;
                        baseMax[i] = sc.colorMax;
                        break;
                    case ParticleSystemGradientMode.Gradient:
                        if (sc.gradient != null)
                        {
                            workGradMax[i] = CloneGradient(sc.gradient, out baseKeysMax[i], out workKeysMax[i]);
                        }
                        break;
                    case ParticleSystemGradientMode.TwoGradients:
                        if (sc.gradientMin != null)
                        {
                            workGradMin[i] = CloneGradient(sc.gradientMin, out baseKeysMin[i], out workKeysMin[i]);
                        }
                        if (sc.gradientMax != null)
                        {
                            workGradMax[i] = CloneGradient(sc.gradientMax, out baseKeysMax[i], out workKeysMax[i]);
                        }
                        break;
                }
            }

            Renderer[] allRenderers = inst.GetComponentsInChildren<Renderer>(true);
            var flashRendererList = new List<Renderer>(allRenderers.Length);
            for (int i = 0; i < allRenderers.Length; i++)
            {
                Renderer r = allRenderers[i];
                if (r == null || r is ParticleSystemRenderer)
                {
                    continue;
                }
                Material sm = r.sharedMaterial;
                if (sm != null && sm.HasProperty(FlashAlphaScalePropId))
                {
                    flashRendererList.Add(r);
                }
            }

            var node = new VisualNode
            {
                RecipeId = recipeId,
                Go = inst,
                Transform = inst.transform,
                Systems = systems,
                FlashScaleRenderers = flashRendererList.Count > 0 ? flashRendererList.ToArray() : null,
                ColorModes = colorModes,
                BaseColorMin = baseMin,
                BaseColorMax = baseMax,
                WorkGradMin = workGradMin,
                WorkGradMax = workGradMax,
                BaseAlphaKeysMin = baseKeysMin,
                BaseAlphaKeysMax = baseKeysMax,
                WorkAlphaKeysMin = workKeysMin,
                WorkAlphaKeysMax = workKeysMax,
                LastAppliedAlphaScale = 1f,
                InUse = false,
            };
            BucketCreatedCounts[recipeId]++;
            AllCreatedNodes.Add(node);
            return node;
        }

        private static Gradient CloneGradient(Gradient src, out GradientAlphaKey[] baseAlphas, out GradientAlphaKey[] workAlphas)
        {
            GradientColorKey[] cKeys = src.colorKeys;
            GradientAlphaKey[] aKeys = src.alphaKeys;
            baseAlphas = new GradientAlphaKey[aKeys.Length];
            workAlphas = new GradientAlphaKey[aKeys.Length];
            Array.Copy(aKeys, baseAlphas, aKeys.Length);
            Array.Copy(aKeys, workAlphas, aKeys.Length);
            var g = new Gradient { mode = src.mode };
            g.SetKeys(cKeys, workAlphas);
            return g;
        }

        private static void ApplyNodeFlashScale(VisualNode node, float alphaScale)
        {
            if (Mathf.Approximately(node.LastAppliedAlphaScale, alphaScale))
            {
                return;
            }
            node.LastAppliedAlphaScale = alphaScale;

            // 同步网格弹片 / 预警环 / 油污贴花 / 电弧光束等非纯 ParticleSystem 渲染器的 _FlashAlphaScale。
            if (node.FlashScaleRenderers != null)
            {
                for (int i = 0; i < node.FlashScaleRenderers.Length; i++)
                {
                    Renderer r = node.FlashScaleRenderers[i];
                    if (r == null)
                    {
                        continue;
                    }
                    r.GetPropertyBlock(SharedFlashMpb);
                    SharedFlashMpb.SetFloat(FlashAlphaScalePropId, alphaScale);
                    r.SetPropertyBlock(SharedFlashMpb);
                }
            }

            if (node.Systems == null)
            {
                return;
            }
            for (int i = 0; i < node.Systems.Length; i++)
            {
                ParticleSystem ps = node.Systems[i];
                if (ps == null)
                {
                    continue;
                }
                ParticleSystem.MainModule main = ps.main;
                switch (node.ColorModes[i])
                {
                    case ParticleSystemGradientMode.Color:
                    {
                        Color c = node.BaseColorMax[i];
                        c.a = Mathf.Clamp01(c.a * alphaScale);
                        main.startColor = c;
                        break;
                    }
                    case ParticleSystemGradientMode.TwoColors:
                    {
                        Color cMin = node.BaseColorMin[i];
                        Color cMax = node.BaseColorMax[i];
                        cMin.a = Mathf.Clamp01(cMin.a * alphaScale);
                        cMax.a = Mathf.Clamp01(cMax.a * alphaScale);
                        main.startColor = new ParticleSystem.MinMaxGradient(cMin, cMax);
                        break;
                    }
                    case ParticleSystemGradientMode.Gradient:
                    {
                        Gradient g = node.WorkGradMax[i];
                        GradientAlphaKey[] src = node.BaseAlphaKeysMax[i];
                        GradientAlphaKey[] dst = node.WorkAlphaKeysMax[i];
                        if (g != null && src != null && dst != null)
                        {
                            for (int k = 0; k < src.Length; k++)
                            {
                                dst[k] = new GradientAlphaKey(Mathf.Clamp01(src[k].alpha * alphaScale), src[k].time);
                            }
                            g.alphaKeys = dst;
                            main.startColor = new ParticleSystem.MinMaxGradient(g);
                        }
                        break;
                    }
                    case ParticleSystemGradientMode.TwoGradients:
                    {
                        Gradient gMin = node.WorkGradMin[i];
                        Gradient gMax = node.WorkGradMax[i];
                        if (gMin != null && gMax != null && node.BaseAlphaKeysMin[i] != null && node.BaseAlphaKeysMax[i] != null)
                        {
                            ScaleGradientAlpha(gMin, node.BaseAlphaKeysMin[i], node.WorkAlphaKeysMin[i], alphaScale);
                            ScaleGradientAlpha(gMax, node.BaseAlphaKeysMax[i], node.WorkAlphaKeysMax[i], alphaScale);
                            main.startColor = new ParticleSystem.MinMaxGradient(gMin, gMax);
                        }
                        break;
                    }
                }
            }
        }

        private static void ScaleGradientAlpha(Gradient g, GradientAlphaKey[] src, GradientAlphaKey[] dst, float alphaScale)
        {
            for (int k = 0; k < src.Length; k++)
            {
                dst[k] = new GradientAlphaKey(Mathf.Clamp01(src[k].alpha * alphaScale), src[k].time);
            }
            g.alphaKeys = dst;
        }

        private static void ReturnNodeToFreeStack(VisualNode node)
        {
            if (node == null)
            {
                return;
            }
            node.InUse = false;
            if (node.Systems != null)
            {
                for (int i = 0; i < node.Systems.Length; i++)
                {
                    ParticleSystem ps = node.Systems[i];
                    if (ps != null)
                    {
                        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    }
                }
            }
            if (node.Go != null && node.Go.activeSelf)
            {
                node.Go.SetActive(false);
            }

            int rid = node.RecipeId;
            if (rid >= 0 && rid < ExpectedPrefabCount)
            {
                int fc = BucketFreeCounts[rid];
                if (fc < MaxPooledPerBucket)
                {
                    BucketFreeStacks[rid][fc] = node;
                    BucketFreeCounts[rid] = fc + 1;
                }
            }
        }

        private static bool InsertActiveHandle(int handle, VisualNode node)
        {
            if (handle <= 0)
            {
                return false;
            }
            int idx = handle & ActiveMapMask;
            for (int probe = 0; probe < ActiveMapSize; probe++)
            {
                int slot = (idx + probe) & ActiveMapMask;
                int existing = ActiveMapHandles[slot];
                if (existing == 0 || existing == handle)
                {
                    ActiveMapHandles[slot] = handle;
                    ActiveMapNodes[slot] = node;
                    return true;
                }
            }
            return false;
        }

        private static bool RemoveActiveHandle(int handle, out VisualNode node)
        {
            node = null;
            if (handle <= 0)
            {
                return false;
            }
            int idx = handle & ActiveMapMask;
            for (int probe = 0; probe < ActiveMapSize; probe++)
            {
                int slot = (idx + probe) & ActiveMapMask;
                int existing = ActiveMapHandles[slot];
                if (existing == 0)
                {
                    return false;
                }
                if (existing == handle)
                {
                    node = ActiveMapNodes[slot];
                    ActiveMapHandles[slot] = 0;
                    ActiveMapNodes[slot] = null;
                    // 回填开放寻址后续簇，防止删除产生断链
                    int next = (slot + 1) & ActiveMapMask;
                    while (ActiveMapHandles[next] != 0)
                    {
                        int moveHandle = ActiveMapHandles[next];
                        VisualNode moveNode = ActiveMapNodes[next];
                        ActiveMapHandles[next] = 0;
                        ActiveMapNodes[next] = null;
                        InsertActiveHandle(moveHandle, moveNode);
                        next = (next + 1) & ActiveMapMask;
                    }
                    return node != null;
                }
            }
            return false;
        }

        private static void DestroyAllVisualNodes()
        {
            Array.Clear(ActiveMapHandles, 0, ActiveMapHandles.Length);
            Array.Clear(ActiveMapNodes, 0, ActiveMapNodes.Length);
            _activeVisualCount = 0;

            for (int b = 0; b < ExpectedPrefabCount; b++)
            {
                Array.Clear(BucketFreeStacks[b], 0, MaxPooledPerBucket);
                BucketFreeCounts[b] = 0;
                BucketCreatedCounts[b] = 0;
            }

            for (int i = 0; i < AllCreatedNodes.Count; i++)
            {
                VisualNode node = AllCreatedNodes[i];
                if (node?.Go != null)
                {
                    if (Application.isPlaying)
                    {
                        Object.Destroy(node.Go);
                    }
                    else
                    {
                        Object.DestroyImmediate(node.Go);
                    }
                }
            }
            AllCreatedNodes.Clear();

            if (_vfxRoot != null)
            {
                if (Application.isPlaying)
                {
                    Object.Destroy(_vfxRoot);
                }
                else
                {
                    Object.DestroyImmediate(_vfxRoot);
                }
                _vfxRoot = null;
            }
        }

        private static void HandleLocatedCue(FeedbackCueId cue, Vector3 worldPosition, string siteId)
        {
            if (!IsBound)
            {
                return;
            }
            if (!FeedbackCues.IsInObservedSite(siteId))
            {
                return;
            }
            int idx = (int)cue;
            if (idx <= 0 || idx >= CueSpecs.Length || !CueSpecs[idx].Valid)
            {
                return;
            }

            ref readonly VfxCueSpec spec = ref CueSpecs[idx];
            Vector3 pos = new Vector3(worldPosition.x, worldPosition.y + spec.HeightOffset, worldPosition.z);
            VfxPool.Spawn(spec.RecipeId, spec.Priority, pos, spec.Scale, spec.Duration, PresentationAccess.FlashReduction);
            RoutedCueCount++;
        }

        private static bool LookupMap(Dictionary<string, string> map, string key, out string prefabName)
        {
            if (!string.IsNullOrEmpty(key) && map.TryGetValue(key, out prefabName))
            {
                return true;
            }
            prefabName = null;
            return false;
        }

        private static void TrySpawnFlashLight(int recipeId, Vector3 worldViewPos, float scale, float alphaScale)
        {
            if (recipeId < 0 || recipeId >= FlashLightByRecipe.Length)
            {
                return;
            }
            ref readonly FlashLightSpec spec = ref FlashLightByRecipe[recipeId];
            if (!spec.Enabled)
            {
                return;
            }
            float clampedScale = Mathf.Clamp(scale, 0.7f, 2.2f);
            Vector3 lightPos = new Vector3(worldViewPos.x, worldViewPos.y + spec.HeightOffset, worldViewPos.z);
            TransientExplosionLightPool.SpawnFlash(
                lightPos,
                spec.Color,
                spec.Intensity,
                spec.Range * clampedScale,
                spec.Duration,
                spec.Priority,
                alphaScale);
        }

        private static FlashLightSpec[] BuildFlashLightTable()
        {
            var table = new FlashLightSpec[ExpectedPrefabCount];
            if (PrefabToRecipeId.TryGetValue("vfx_attack_explosion", out int expId))
            {
                table[expId] = new FlashLightSpec(new Color(1.0f, 0.56f, 0.18f), 8.0f, 16.0f, 0.38f, 2, 1.2f);
            }
            if (PrefabToRecipeId.TryGetValue("vfx_reaction_fuel_blast", out int fuelId))
            {
                table[fuelId] = new FlashLightSpec(new Color(1.0f, 0.44f, 0.12f), 10.0f, 20.0f, 0.48f, 3, 1.4f);
            }
            if (PrefabToRecipeId.TryGetValue("vfx_reaction_deflagrate", out int deflagId))
            {
                table[deflagId] = new FlashLightSpec(new Color(1.0f, 0.48f, 0.15f), 9.0f, 18.0f, 0.45f, 2, 1.3f);
            }
            return table;
        }

        private static Dictionary<string, int> BuildPrefabIndex()
        {
            var dict = new Dictionary<string, int>(AllPrefabNames.Length, StringComparer.Ordinal);
            for (int i = 0; i < AllPrefabNames.Length; i++)
            {
                dict[AllPrefabNames[i]] = i;
            }
            return dict;
        }

        private static VfxCueSpec[] BuildCueSpecs()
        {
            var index = PrefabToRecipeId;
            var specs = new VfxCueSpec[(int)FeedbackCueId.Max];
            int count = 0;

            void Set(FeedbackCueId cue, string prefab, ProceduralVfxRecipe fallback, VfxPriority prio,
                float scale, float duration, float height = 0.06f, bool flat = false)
            {
                int id = index.TryGetValue(prefab, out int mapped) ? mapped : (int)fallback;
                specs[(int)cue] = new VfxCueSpec(prefab, id, fallback, prio, scale, duration, height, flat);
                count++;
            }

            // P0_AlertBoss: Boss phases, lockout warnings, orbital/area telegraphs, major alerts
            Set(FeedbackCueId.BossPhase, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.2f, 1.0f, 0.06f, true);
            Set(FeedbackCueId.BossLockoutWarning, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.8f, 1.2f, 0.06f, true);
            Set(FeedbackCueId.BossLockoutActive, "vfx_signal_blackout", ProceduralVfxRecipe.SignalPulse, VfxPriority.P0_AlertBoss, 3.0f, 1.0f, 0.08f, true);
            Set(FeedbackCueId.BossDestroyed, "vfx_reaction_annihilate", ProceduralVfxRecipe.Burst, VfxPriority.P0_AlertBoss, 3.5f, 1.2f, 1.0f, false);
            Set(FeedbackCueId.CoreDestroyed, "vfx_reaction_annihilate", ProceduralVfxRecipe.Burst, VfxPriority.P0_AlertBoss, 3.5f, 1.2f, 1.0f, false);
            Set(FeedbackCueId.BeaconLaunch, "vfx_warning_orbital", ProceduralVfxRecipe.Beam, VfxPriority.P0_AlertBoss, 2.5f, 1.4f, 0.1f, true);
            Set(FeedbackCueId.WorldEventWarning, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.4f, 1.1f, 0.06f, true);
            Set(FeedbackCueId.SilentSilenceWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.4f, 1.0f, 0.06f, true);
            Set(FeedbackCueId.SilentSilence, "vfx_signal_blackout", ProceduralVfxRecipe.SignalPulse, VfxPriority.P0_AlertBoss, 3.2f, 1.2f, 0.08f, true);
            Set(FeedbackCueId.FoundrySalvoWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.0f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.FoundryBossAntiAir, "vfx_warning_line", ProceduralVfxRecipe.WarningLine, VfxPriority.P0_AlertBoss, 2.5f, 1.0f, 0.08f, true);
            Set(FeedbackCueId.FoundryBossBerserk, "vfx_attack_overheat", ProceduralVfxRecipe.Burst, VfxPriority.P0_AlertBoss, 2.4f, 1.0f, 0.9f, false);
            Set(FeedbackCueId.FoundryBossArenaReset, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 3.0f, 1.0f, 0.06f, true);
            Set(FeedbackCueId.ClaritySprayWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 1.8f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.ClaritySprayWarnCryo, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 1.8f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.ClarityPivotWarn, "vfx_warning_line", ProceduralVfxRecipe.WarningLine, VfxPriority.P0_AlertBoss, 2.4f, 0.9f, 0.08f, true);
            Set(FeedbackCueId.ClarityBurstWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 1.8f, 0.8f, 0.06f, true);
            Set(FeedbackCueId.ClarityDroneWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 1.6f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.OverclockMeltWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.2f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.OverclockModeWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.0f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.EmberVentWarn, "vfx_warning_ground", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.2f, 0.9f, 0.06f, true);
            Set(FeedbackCueId.EmberCountdown, "vfx_warning_orbital", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.6f, 0.9f, 0.08f, true);
            Set(FeedbackCueId.EmberBlast, "vfx_reaction_fuel_blast", ProceduralVfxRecipe.Burst, VfxPriority.P0_AlertBoss, 3.2f, 1.0f, 0.8f, false);
            Set(FeedbackCueId.FleetBeamAim, "vfx_warning_line", ProceduralVfxRecipe.WarningLine, VfxPriority.P0_AlertBoss, 2.6f, 0.9f, 0.08f, true);
            Set(FeedbackCueId.FleetStrikeMark, "vfx_warning_orbital", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.8f, 1.2f, 0.08f, true);
            Set(FeedbackCueId.FleetPodWarn, "vfx_warning_worm", ProceduralVfxRecipe.WarningCircle, VfxPriority.P0_AlertBoss, 2.2f, 1.0f, 0.06f, true);
            Set(FeedbackCueId.PowerLost, "vfx_signal_blackout", ProceduralVfxRecipe.SignalPulse, VfxPriority.P0_AlertBoss, 1.8f, 0.8f, 0.1f, true);

            // P1_ReactionFaction: Elemental/tag reactions, signal transitions, faction specials
            Set(FeedbackCueId.ReactionMarkJump, "vfx_reaction_marked_hop", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.6f, 0.6f, 0.06f, true);
            Set(FeedbackCueId.ReactionMeltOverload, "vfx_reaction_molten_overload", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.5f, 0.55f, 0.06f, true);
            Set(FeedbackCueId.TagReaction, "vfx_reaction_short_circuit", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.3f, 0.5f, 0.08f, true);
            Set(FeedbackCueId.SignalLost, "vfx_signal_disconnect", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.5f, 0.6f, 0.06f, true);
            Set(FeedbackCueId.SignalRestored, "vfx_signal_recapture", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.5f, 0.55f, 0.06f, true);
            Set(FeedbackCueId.SignalLinkWarning, "vfx_signal_coverage", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.4f, 0.6f, 0.06f, true);
            Set(FeedbackCueId.Takeover, "vfx_signal_uplink", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.6f, 0.7f, 0.2f, true);
            Set(FeedbackCueId.UplinkLeave, "vfx_signal_leave", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.2f, 0.5f, 0.2f, true);
            Set(FeedbackCueId.PowerRestored, "vfx_signal_root_capture", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.6f, 0.6f, 0.1f, true);
            Set(FeedbackCueId.SilentReveal, "vfx_signal_ghost_capture", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.4f, 0.6f, 0.2f, false);
            Set(FeedbackCueId.SilentDeflect, "vfx_status_deflect", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.2f, 0.45f, 0.9f, false);
            Set(FeedbackCueId.SilentReflect, "vfx_status_deflect", ProceduralVfxRecipe.Spark, VfxPriority.P1_ReactionFaction, 1.3f, 0.4f, 0.9f, false);
            Set(FeedbackCueId.SilentSever, "vfx_signal_disconnect", ProceduralVfxRecipe.Beam, VfxPriority.P1_ReactionFaction, 1.5f, 0.6f, 0.3f, true);
            Set(FeedbackCueId.SilentRelayJump, "vfx_signal_hop", ProceduralVfxRecipe.SignalPulse, VfxPriority.P1_ReactionFaction, 1.5f, 0.55f, 0.2f, true);
            Set(FeedbackCueId.FoundryIntercept, "vfx_status_deflect", ProceduralVfxRecipe.Spark, VfxPriority.P1_ReactionFaction, 1.1f, 0.35f, 1.2f, false);
            Set(FeedbackCueId.FoundryAirburst, "vfx_attack_explosion", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.6f, 0.5f, 1.6f, false);
            Set(FeedbackCueId.FoundryMineArmed, "vfx_attack_fuse_trace", ProceduralVfxRecipe.WarningCircle, VfxPriority.P1_ReactionFaction, 1.1f, 0.6f, 0.08f, true);
            Set(FeedbackCueId.FoundryMineBlast, "vfx_reaction_fuel_blast", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.8f, 0.55f, 0.2f, false);
            Set(FeedbackCueId.FoundryCharge, "vfx_carrier_heavy", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.5f, 0.5f, 0.4f, false);
            Set(FeedbackCueId.FoundryDeploy, "vfx_carrier_field", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.5f, 0.5f, 0.08f, true);
            Set(FeedbackCueId.ClaritySpray, "vfx_reaction_acid_burn", ProceduralVfxRecipe.SteamPuff, VfxPriority.P1_ReactionFaction, 1.5f, 0.6f, 0.2f, true);
            Set(FeedbackCueId.ClaritySprayCryo, "vfx_status_frozen", ProceduralVfxRecipe.SteamPuff, VfxPriority.P1_ReactionFaction, 1.5f, 0.6f, 0.2f, true);
            Set(FeedbackCueId.ClarityBurst, "vfx_reaction_deflagrate", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.7f, 0.55f, 0.4f, false);
            Set(FeedbackCueId.ClarityDeflagrate, "vfx_reaction_deflagrate", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 2.0f, 0.6f, 0.5f, false);
            Set(FeedbackCueId.ClaritySlickIgnite, "vfx_status_burning", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.6f, 0.6f, 0.1f, true);
            Set(FeedbackCueId.ClarityFreeze, "vfx_status_frozen", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.3f, 0.65f, 0.15f, true);
            Set(FeedbackCueId.ClaritySplit, "vfx_reaction_dissolve", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.5f, 0.55f, 0.6f, false);
            Set(FeedbackCueId.ClarityPoolWashed, "vfx_reaction_steam", ProceduralVfxRecipe.SteamPuff, VfxPriority.P1_ReactionFaction, 1.4f, 0.6f, 0.12f, true);
            Set(FeedbackCueId.ClarityAcid, "vfx_status_acid", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.3f, 0.55f, 0.1f, true);
            Set(FeedbackCueId.OverclockShutdown, "vfx_reaction_circuit_fuse", ProceduralVfxRecipe.SteamPuff, VfxPriority.P1_ReactionFaction, 1.4f, 0.6f, 0.8f, false);
            Set(FeedbackCueId.OverclockVent, "vfx_reaction_steam", ProceduralVfxRecipe.SteamPuff, VfxPriority.P1_ReactionFaction, 1.3f, 0.5f, 0.9f, false);
            Set(FeedbackCueId.OverclockBurst, "vfx_reaction_thermal_shock", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.9f, 0.6f, 0.6f, false);
            Set(FeedbackCueId.OverclockMode, "vfx_status_charged", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.5f, 0.55f, 0.7f, false);
            Set(FeedbackCueId.EmgPhaseEnter, "vfx_status_shocked", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.2f, 0.5f, 0.6f, false);
            Set(FeedbackCueId.EmgPhaseBroken, "vfx_reaction_brittle", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.4f, 0.5f, 0.7f, false);
            Set(FeedbackCueId.EmberVent, "vfx_reaction_steam", ProceduralVfxRecipe.SteamPuff, VfxPriority.P1_ReactionFaction, 1.8f, 0.7f, 0.9f, false);
            Set(FeedbackCueId.FleetBeam, "vfx_carrier_beam", ProceduralVfxRecipe.Beam, VfxPriority.P1_ReactionFaction, 2.0f, 0.7f, 0.8f, false);
            Set(FeedbackCueId.FleetInertRecover, "vfx_status_reclaim", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.5f, 0.6f, 0.08f, true);
            Set(FeedbackCueId.FleetStrikeCancel, "vfx_reaction_insulate", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.5f, 0.5f, 0.1f, true);
            Set(FeedbackCueId.FleetStrike, "vfx_carrier_area", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 2.8f, 0.85f, 0.2f, true);
            Set(FeedbackCueId.FleetPodLand, "vfx_attack_explosion", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 2.0f, 0.65f, 0.15f, false);
            Set(FeedbackCueId.FleetFormationBroken, "vfx_status_execute", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.4f, 0.5f, 0.5f, true);
            Set(FeedbackCueId.FleetShieldBreak, "vfx_reaction_vitrify", ProceduralVfxRecipe.Burst, VfxPriority.P1_ReactionFaction, 1.6f, 0.55f, 0.8f, false);
            Set(FeedbackCueId.ReadingZone, "vfx_carrier_area", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.3f, 0.5f, 0.06f, true);
            Set(FeedbackCueId.ReadingEcho, "vfx_carrier_field", ProceduralVfxRecipe.Ring, VfxPriority.P1_ReactionFaction, 1.2f, 0.45f, 0.2f, true);
            Set(FeedbackCueId.ReadingDrone, "vfx_carrier_drone", ProceduralVfxRecipe.Spark, VfxPriority.P1_ReactionFaction, 1.1f, 0.5f, 0.8f, false);
            Set(FeedbackCueId.ReadingThorns, "vfx_carrier_melee", ProceduralVfxRecipe.Spark, VfxPriority.P1_ReactionFaction, 1.0f, 0.35f, 0.7f, false);

            // P2_Combat: Weapon fire, hits, armor deflect, explosions, overheat
            Set(FeedbackCueId.WeaponFire, "vfx_attack_muzzle", ProceduralVfxRecipe.Spark, VfxPriority.P2_Combat, 0.9f, 0.18f, 1.0f, false);
            Set(FeedbackCueId.CannonCharge, "vfx_attack_fuse_trace", ProceduralVfxRecipe.Ring, VfxPriority.P2_Combat, 1.1f, 0.4f, 1.0f, false);
            Set(FeedbackCueId.CannonFire, "vfx_carrier_heavy", ProceduralVfxRecipe.Burst, VfxPriority.P2_Combat, 1.5f, 0.35f, 1.1f, false);
            Set(FeedbackCueId.EnemyHit, "vfx_attack_hit", ProceduralVfxRecipe.Spark, VfxPriority.P2_Combat, 1.0f, 0.22f, 1.1f, false);
            Set(FeedbackCueId.ArmorHit, "vfx_status_deflect", ProceduralVfxRecipe.Ring, VfxPriority.P2_Combat, 1.0f, 0.3f, 1.1f, false);
            Set(FeedbackCueId.EnemyDestroyed, "vfx_attack_explosion", ProceduralVfxRecipe.Burst, VfxPriority.P2_Combat, 1.6f, 0.5f, 1.0f, false);
            Set(FeedbackCueId.EnemyAttack, "vfx_attack_muzzle", ProceduralVfxRecipe.Spark, VfxPriority.P2_Combat, 0.85f, 0.18f, 1.3f, false);
            Set(FeedbackCueId.MachineDamaged, "vfx_attack_hit", ProceduralVfxRecipe.Spark, VfxPriority.P2_Combat, 0.95f, 0.25f, 1.0f, false);
            Set(FeedbackCueId.MachineDestroyed, "vfx_attack_explosion", ProceduralVfxRecipe.Burst, VfxPriority.P2_Combat, 1.9f, 0.65f, 0.9f, false);
            Set(FeedbackCueId.WeaponOverheat, "vfx_attack_overheat", ProceduralVfxRecipe.SteamPuff, VfxPriority.P2_Combat, 1.1f, 0.55f, 1.1f, false);

            // P3_Ambient: Construction, pickups, logistics markers, environmental matter cues
            Set(FeedbackCueId.BuildComplete, "vfx_carrier_repair", ProceduralVfxRecipe.Ring, VfxPriority.P3_Ambient, 1.2f, 0.5f, 0.15f, true);
            Set(FeedbackCueId.StorageFull, "vfx_logistics_block_marker", ProceduralVfxRecipe.Ring, VfxPriority.P3_Ambient, 1.0f, 0.6f, 0.8f, false);
            Set(FeedbackCueId.ProductionComplete, "vfx_carrier_repair", ProceduralVfxRecipe.Spark, VfxPriority.P3_Ambient, 0.9f, 0.45f, 0.5f, false);
            Set(FeedbackCueId.Pickup, "vfx_status_reclaim", ProceduralVfxRecipe.Spark, VfxPriority.P3_Ambient, 0.85f, 0.4f, 0.4f, false);
            Set(FeedbackCueId.MatterSpawn, "vfx_reaction_silt", ProceduralVfxRecipe.SteamPuff, VfxPriority.P3_Ambient, 1.0f, 0.5f, 0.08f, true);
            Set(FeedbackCueId.MatterEnter, "vfx_status_wet", ProceduralVfxRecipe.Ring, VfxPriority.P3_Ambient, 0.9f, 0.4f, 0.06f, true);
            Set(FeedbackCueId.WorldEventNotice, "vfx_signal_coverage", ProceduralVfxRecipe.SignalPulse, VfxPriority.P3_Ambient, 1.3f, 0.6f, 0.1f, true);

            MappedCueCount = count;
            return specs;
        }

        private static Dictionary<string, string> BuildReactionMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["acid_burn"] = "vfx_reaction_acid_burn",
            ["annihilate"] = "vfx_reaction_annihilate",
            ["brittle"] = "vfx_reaction_brittle",
            ["cement"] = "vfx_reaction_cement",
            ["chain_rust"] = "vfx_reaction_chain_rust",
            ["circuit_fuse"] = "vfx_reaction_circuit_fuse",
            ["deflagrate"] = "vfx_reaction_deflagrate",
            ["dissolve"] = "vfx_reaction_dissolve",
            ["electrolysis"] = "vfx_reaction_electrolysis",
            ["fuel_blast"] = "vfx_reaction_fuel_blast",
            ["insulate"] = "vfx_reaction_insulate",
            ["marked_hop"] = "vfx_reaction_marked_hop",
            ["molten_overload"] = "vfx_reaction_molten_overload",
            ["short_circuit"] = "vfx_reaction_short_circuit",
            ["silt"] = "vfx_reaction_silt",
            ["steam"] = "vfx_reaction_steam",
            ["sticky"] = "vfx_reaction_sticky",
            ["thermal_shock"] = "vfx_reaction_thermal_shock",
            ["vitrify"] = "vfx_reaction_vitrify",
        };

        private static Dictionary<string, string> BuildStatusMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["acid"] = "vfx_status_acid",
            ["burning"] = "vfx_status_burning",
            ["charged"] = "vfx_status_charged",
            ["deflect"] = "vfx_status_deflect",
            ["execute"] = "vfx_status_execute",
            ["frozen"] = "vfx_status_frozen",
            ["magnetized"] = "vfx_status_magnetized",
            ["oiled"] = "vfx_status_oiled",
            ["reclaim"] = "vfx_status_reclaim",
            ["shocked"] = "vfx_status_shocked",
            ["slow"] = "vfx_status_slow",
            ["wet"] = "vfx_status_wet",
        };

        private static Dictionary<string, string> BuildSignalMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["blackout"] = "vfx_signal_blackout",
            ["coverage"] = "vfx_signal_coverage",
            ["disconnect"] = "vfx_signal_disconnect",
            ["ghost_capture"] = "vfx_signal_ghost_capture",
            ["hop"] = "vfx_signal_hop",
            ["leave"] = "vfx_signal_leave",
            ["recapture"] = "vfx_signal_recapture",
            ["root_capture"] = "vfx_signal_root_capture",
            ["uplink"] = "vfx_signal_uplink",
        };

        private static Dictionary<string, string> BuildWarningMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ground"] = "vfx_warning_ground",
            ["line"] = "vfx_warning_line",
            ["orbital"] = "vfx_warning_orbital",
            ["worm"] = "vfx_warning_worm",
        };

        private static Dictionary<string, string> BuildWeatherMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["acid_rain"] = "vfx_weather_acid_rain",
            ["cold_wave"] = "vfx_weather_cold_wave",
            ["sandstorm"] = "vfx_weather_sandstorm",
        };

        private static Dictionary<string, string> BuildCarrierMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["area"] = "vfx_carrier_area",
            ["beam"] = "vfx_carrier_beam",
            ["drone"] = "vfx_carrier_drone",
            ["field"] = "vfx_carrier_field",
            ["heavy"] = "vfx_carrier_heavy",
            ["melee"] = "vfx_carrier_melee",
            ["projectile"] = "vfx_carrier_projectile",
            ["repair"] = "vfx_carrier_repair",
        };

        private static Dictionary<string, string> BuildLogisticsMap() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["block_marker"] = "vfx_logistics_block_marker",
            ["frozen"] = "vfx_logistics_frozen",
            ["leak"] = "vfx_logistics_leak",
        };
    }
}
