// M5 / PL-EVT-01 Shared contract, sub-flags, and zero-clone visual helpers for world event visuals.
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.View.Presentation.Art;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>Uniform event visual contract shared by all 8 world event visuals.</summary>
    public interface IWorldEventVisual
    {
        string EventId { get; }
        bool Enabled { get; set; }
        int ActiveObjectCount { get; }
        void Tick(double nowSeconds, float dt, bool flashReduced);
        void Clear();
    }

    /// <summary>Canonical IDs for all 8 M5 world event presentation visuals.</summary>
    public static class WorldEventIds
    {
        public const string Worm = "evt.worm";
        public const string Ghost = "evt.ghost";
        public const string Orbital = "evt.orbital";
        public const string Caravan = "evt.caravan";
        public const string Decoy = "evt.decoy";
        public const string WhiteTide = "evt.whitetide";
        public const string Flagship = "evt.flagship";
        public const string BossMega = "evt.bossmega";
    }

    /// <summary>
    /// Independent per-event sub-switches (all enabled by default).
    /// Toggling any switch off immediately invokes the bound callback to clear residual objects.
    /// </summary>
    public sealed class WorldEventSubFlags
    {
        private bool _enableWorm = true;
        private bool _enableGhost = true;
        private bool _enableOrbital = true;
        private bool _enableCaravan = true;
        private bool _enableDecoy = true;
        private bool _enableWhiteTide = true;
        private bool _enableFlagship = true;
        private bool _enableBossMega = true;

        private readonly Action<string, bool> _onChanged;

        public WorldEventSubFlags(Action<string, bool> onChanged = null)
        {
            _onChanged = onChanged;
        }

        public bool EnableWorm
        {
            get => _enableWorm;
            set => SetFlag(ref _enableWorm, WorldEventIds.Worm, value);
        }

        public bool EnableGhost
        {
            get => _enableGhost;
            set => SetFlag(ref _enableGhost, WorldEventIds.Ghost, value);
        }

        public bool EnableOrbital
        {
            get => _enableOrbital;
            set => SetFlag(ref _enableOrbital, WorldEventIds.Orbital, value);
        }

        public bool EnableCaravan
        {
            get => _enableCaravan;
            set => SetFlag(ref _enableCaravan, WorldEventIds.Caravan, value);
        }

        public bool EnableDecoy
        {
            get => _enableDecoy;
            set => SetFlag(ref _enableDecoy, WorldEventIds.Decoy, value);
        }

        public bool EnableWhiteTide
        {
            get => _enableWhiteTide;
            set => SetFlag(ref _enableWhiteTide, WorldEventIds.WhiteTide, value);
        }

        public bool EnableFlagship
        {
            get => _enableFlagship;
            set => SetFlag(ref _enableFlagship, WorldEventIds.Flagship, value);
        }

        public bool EnableBossMega
        {
            get => _enableBossMega;
            set => SetFlag(ref _enableBossMega, WorldEventIds.BossMega, value);
        }

        public bool IsEnabled(string eventId)
        {
            if (string.IsNullOrEmpty(eventId))
            {
                return false;
            }
            if (string.Equals(eventId, WorldEventIds.Worm, StringComparison.Ordinal)) return _enableWorm;
            if (string.Equals(eventId, WorldEventIds.Ghost, StringComparison.Ordinal)) return _enableGhost;
            if (string.Equals(eventId, WorldEventIds.Orbital, StringComparison.Ordinal)) return _enableOrbital;
            if (string.Equals(eventId, WorldEventIds.Caravan, StringComparison.Ordinal)) return _enableCaravan;
            if (string.Equals(eventId, WorldEventIds.Decoy, StringComparison.Ordinal)) return _enableDecoy;
            if (string.Equals(eventId, WorldEventIds.WhiteTide, StringComparison.Ordinal)) return _enableWhiteTide;
            if (string.Equals(eventId, WorldEventIds.Flagship, StringComparison.Ordinal)) return _enableFlagship;
            if (string.Equals(eventId, WorldEventIds.BossMega, StringComparison.Ordinal)) return _enableBossMega;
            return true;
        }

        public void SetEnabled(string eventId, bool enabled)
        {
            if (string.IsNullOrEmpty(eventId))
            {
                return;
            }
            if (string.Equals(eventId, WorldEventIds.Worm, StringComparison.Ordinal)) EnableWorm = enabled;
            else if (string.Equals(eventId, WorldEventIds.Ghost, StringComparison.Ordinal)) EnableGhost = enabled;
            else if (string.Equals(eventId, WorldEventIds.Orbital, StringComparison.Ordinal)) EnableOrbital = enabled;
            else if (string.Equals(eventId, WorldEventIds.Caravan, StringComparison.Ordinal)) EnableCaravan = enabled;
            else if (string.Equals(eventId, WorldEventIds.Decoy, StringComparison.Ordinal)) EnableDecoy = enabled;
            else if (string.Equals(eventId, WorldEventIds.WhiteTide, StringComparison.Ordinal)) EnableWhiteTide = enabled;
            else if (string.Equals(eventId, WorldEventIds.Flagship, StringComparison.Ordinal)) EnableFlagship = enabled;
            else if (string.Equals(eventId, WorldEventIds.BossMega, StringComparison.Ordinal)) EnableBossMega = enabled;
        }

        public void ResetAll(bool value = true)
        {
            EnableWorm = value;
            EnableGhost = value;
            EnableOrbital = value;
            EnableCaravan = value;
            EnableDecoy = value;
            EnableWhiteTide = value;
            EnableFlagship = value;
            EnableBossMega = value;
        }

        private void SetFlag(ref bool field, string eventId, bool value)
        {
            if (field == value)
            {
                return;
            }
            field = value;
            _onChanged?.Invoke(eventId, value);
        }
    }

    /// <summary>
    /// Shared constants, timing clamps, zero-clone material/MPB helpers, and cached procedural meshes
    /// mounted exclusively under <c>[PresentationRoot]/[WorldEvents]</c>.
    /// Zero colliders, zero cloned materials, zero leftover objects after cleanup.
    /// </summary>
    public static class WorldEventVisualBase
    {
        public const float MinThreatTelegraphSeconds = 0.8f;
        public const float MaxPulseHz = 3.0f;
        public const string EventsRootName = "[WorldEvents]";

        public static readonly int ColorId = Shader.PropertyToID("_Color");
        public static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        public static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

        private static GameObject _eventsRoot;
        private static Material _sharedTransparentMaterial;
        private static Material _sharedUnlitMaterial;
        private static Material _sharedGlowMaterial;
        private static Material _sharedBeamMaterial;
        private static Material _sharedRadialMaterial;
        private static Material _sharedLitMaterial;
        private static Texture2D _softBeamTex;
        private static Texture2D _softRadialTex;
        private static MaterialPropertyBlock _sharedMpb;

        private static Mesh _ringMesh;
        private static Mesh _discMesh;
        private static Mesh _cylinderMesh;
        private static Mesh _boxMesh;
        private static Mesh _sphereShellMesh;
        private static readonly Dictionary<int, Mesh> CustomRingMeshes = new Dictionary<int, Mesh>(4);
        private static readonly Dictionary<string, GameObject> FormalPrefabCache = new Dictionary<string, GameObject>(16, StringComparer.Ordinal);
        private static readonly HashSet<string> FormalPrefabInFlight = new HashSet<string>(16, StringComparer.Ordinal);
        private static readonly List<GameObject> OwnedRuntimePrefabs = new List<GameObject>(16);
        private static IArtAssetSource _runtimePrefabSource;
        private static int _prefabLoadGeneration = 1;

        /// <summary>Optional runtime prefab resolver hook (e.g. YooAsset cache); Editor automatically resolves AssetDatabase paths.</summary>
        public static Func<string, GameObject> FormalPrefabResolver;

        private static readonly string[] AllFormalEventPrefabPaths =
        {
            WormHeadPrefabPath,
            DropPodPrefabPath,
            CaravanPrefabPath,
            DecoyTerminalPrefabPath,
            WhiteTideLandingPodPrefabPath,
            FlagshipHullPrefabPath,
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_foundation/bld_player_megastructure_foundation.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_energy/bld_player_megastructure_energy.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_antenna/bld_player_megastructure_antenna.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_calibration/bld_player_megastructure_calibration.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_ignition/bld_player_megastructure_ignition.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_foundry_core_body/bos_foundry_core_body.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_silent_overmind_body/bos_silent_overmind_body.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_pristine_baptistery_body/bos_pristine_baptistery_body.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_overclocked_mainframe_body/bos_overclocked_mainframe_body.prefab",
        };

        /// <summary>Formal 3D asset paths used by M5 world event visuals.</summary>
        public const string WormHeadPrefabPath = "Assets/GameRes/Raw/Actor/Enemy/enm_neutral_boring_worm_base/enm_neutral_boring_worm_base.prefab";
        public const string DropPodPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_drop_pod_base/mch_player_drop_pod_base.prefab";
        public const string CaravanPrefabPath = "Assets/GameRes/Raw/Actor/Enemy/enm_neutral_caravan_base/enm_neutral_caravan_base.prefab";
        public const string DecoyTerminalPrefabPath = "Assets/GameRes/Raw/Actor/Enemy/enm_neutral_decoy_terminal_base/enm_neutral_decoy_terminal_base.prefab";
        public const string WhiteTideLandingPodPrefabPath = "Assets/GameRes/Raw/Actor/Enemy/enm_whitetide_landing_pod_base/enm_whitetide_landing_pod_base.prefab";
        public const string FlagshipHullPrefabPath = "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_whitetide_homecoming_hull/bos_whitetide_homecoming_hull.prefab";

        public static readonly string[] MegastructureStagePrefabPaths =
        {
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_foundation/bld_player_megastructure_foundation.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_energy/bld_player_megastructure_energy.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_antenna/bld_player_megastructure_antenna.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_calibration/bld_player_megastructure_calibration.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_megastructure_ignition/bld_player_megastructure_ignition.prefab",
        };

        public static string BossPrefabPathForFaction(string faction)
        {
            if (string.IsNullOrEmpty(faction))
            {
                return "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_foundry_core_body/bos_foundry_core_body.prefab";
            }
            string lower = faction.ToLowerInvariant();
            if (lower.Contains("silent"))
                return "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_silent_overmind_body/bos_silent_overmind_body.prefab";
            if (lower.Contains("clarity") || lower.Contains("chemical"))
                return "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_pristine_baptistery_body/bos_pristine_baptistery_body.prefab";
            if (lower.Contains("overclock"))
                return "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_overclocked_mainframe_body/bos_overclocked_mainframe_body.prefab";
            if (lower.Contains("fleet") || lower.Contains("whitetide") || lower.Contains("baptism"))
                return FlagshipHullPrefabPath;
            return "Assets/GameRes/Raw/Actor/Enemy/Boss/bos_foundry_core_body/bos_foundry_core_body.prefab";
        }

        /// <summary>全平台（Editor + Player Build）异步预加载 M5 全部 15 个正式 3D 事件 Prefab（经 YooAsset 文件名地址，释放时成对归零）。</summary>
        public static async UniTask PreloadFormalPrefabsAsync()
        {
            for (int i = 0; i < AllFormalEventPrefabPaths.Length; i++)
            {
                await PreloadFormalPrefabOneAsync(AllFormalEventPrefabPaths[i]);
            }
        }

        private static async UniTask PreloadFormalPrefabOneAsync(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
            {
                return;
            }
            if (FormalPrefabCache.TryGetValue(assetPath, out GameObject existing) && existing != null)
            {
                return;
            }
            if (!FormalPrefabInFlight.Add(assetPath))
            {
                return;
            }

            int gen = _prefabLoadGeneration;
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            string location = System.IO.Path.GetFileNameWithoutExtension(assetPath);
            GameObject loaded = null;
            try
            {
                if (source != null && !string.IsNullOrEmpty(location))
                {
                    loaded = await source.LoadPrefabAsync(location);
                }
            }
            catch (Exception)
            {
                loaded = null;
            }
            finally
            {
                if (gen == _prefabLoadGeneration)
                {
                    FormalPrefabInFlight.Remove(assetPath);
                }
            }

            if (loaded == null)
            {
                return;
            }
            if (gen != _prefabLoadGeneration)
            {
                source.Release(loaded);
                return;
            }
            if (FormalPrefabCache.TryGetValue(assetPath, out GameObject raced) && raced != null)
            {
                source.Release(loaded);
                return;
            }

            _runtimePrefabSource ??= source;
            OwnedRuntimePrefabs.Add(loaded);
            FormalPrefabCache[assetPath] = loaded;
        }

        /// <summary>
        /// Instantiates a formal 3D prefab under EventsRoot (stripped of colliders, zero cloned materials, DontSave in edit mode).
        /// Returns null when the asset is unavailable so callers can cleanly fall back to procedural meshes.
        /// </summary>
        public static GameObject TryInstantiateFormalPrefab(string assetPath, string instanceName, Transform parent = null)
        {
            if (string.IsNullOrEmpty(assetPath))
            {
                return null;
            }
            if (!FormalPrefabCache.TryGetValue(assetPath, out GameObject prefab) || prefab == null)
            {
                if (FormalPrefabResolver != null)
                {
                    prefab = FormalPrefabResolver(assetPath);
                }
#if UNITY_EDITOR
                if (prefab == null)
                {
                    prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                }
#endif
                if (prefab != null)
                {
                    FormalPrefabCache[assetPath] = prefab;
                }
                else
                {
                    PreloadFormalPrefabOneAsync(assetPath).Forget();
                }
            }
            if (prefab == null)
            {
                return null;
            }

            Transform targetParent = parent != null ? parent : EventsRoot;
            GameObject inst = Object.Instantiate(prefab, targetParent, false);
            inst.name = string.IsNullOrEmpty(instanceName) ? prefab.name : instanceName;
            inst.transform.localPosition = Vector3.zero;
            inst.transform.localRotation = Quaternion.Euler(0f, -90f, 0f);
            inst.transform.localScale = Vector3.one;

            Collider[] cols = inst.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < cols.Length; i++)
            {
                if (cols[i] != null)
                {
                    DestroyObjectSafe(cols[i]);
                }
            }
            if (!Application.isPlaying)
            {
                Transform[] all = inst.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    all[i].gameObject.hideFlags = HideFlags.DontSave;
                }
            }
            return inst;
        }

        public static Transform FindDeepChild(Transform root, string exactName)
        {
            if (root == null || string.IsNullOrEmpty(exactName))
            {
                return null;
            }
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].name, exactName, StringComparison.OrdinalIgnoreCase))
                {
                    return all[i];
                }
            }
            return null;
        }

        public static bool EventsRootExists => _eventsRoot != null;
        public static int EventsRootChildCount => _eventsRoot != null ? _eventsRoot.transform.childCount : 0;

        /// <summary>Lazily creates and returns [PresentationRoot]/[WorldEvents].</summary>
        public static Transform EventsRoot
        {
            get
            {
                if (_eventsRoot == null)
                {
                    _eventsRoot = new GameObject(EventsRootName);
                    _eventsRoot.transform.SetParent(PresentationHost.Root, false);
                    if (!Application.isPlaying)
                    {
                        _eventsRoot.hideFlags = HideFlags.DontSave;
                    }
                }
                return _eventsRoot.transform;
            }
        }

        public static MaterialPropertyBlock SharedMpb
        {
            get
            {
                if (_sharedMpb == null)
                {
                    _sharedMpb = new MaterialPropertyBlock();
                }
                return _sharedMpb;
            }
        }

        public static Material SharedTransparentMaterial
        {
            get
            {
                if (_sharedTransparentMaterial == null)
                {
                    _sharedTransparentMaterial = CreateSharedMaterial(PresentationMaterialUse.Transparent, "PL_WorldEvents_Transparent", 3000);
                }
                return _sharedTransparentMaterial;
            }
        }

        public static Material SharedUnlitMaterial
        {
            get
            {
                if (_sharedUnlitMaterial == null)
                {
                    _sharedUnlitMaterial = CreateSharedMaterial(PresentationMaterialUse.Unlit, "PL_WorldEvents_Unlit", 3000);
                }
                return _sharedUnlitMaterial;
            }
        }

        public static Material SharedGlowMaterial
        {
            get
            {
                if (_sharedGlowMaterial == null)
                {
                    _sharedGlowMaterial = CreateSharedMaterial(PresentationMaterialUse.Glow, "PL_WorldEvents_Glow", 3000);
                }
                return _sharedGlowMaterial;
            }
        }

        /// <summary>纵向柔和渐变光柱/尾迹/尘柱材质（底部柔入、顶部透明淡出，杜绝硬边塑料圆柱）。</summary>
        public static Material SharedBeamMaterial
        {
            get
            {
                if (_sharedBeamMaterial == null)
                {
                    _sharedBeamMaterial = CreateSoftTexturedMaterial("PL_WorldEvents_SoftBeam", EnsureSoftBeamTexture(), additive: true);
                }
                return _sharedBeamMaterial;
            }
        }

        /// <summary>径向高斯柔边材质（用于旗舰地面投影与高空舰队柔和光点，杜绝硬边纯色圆盘/塑料球）。</summary>
        public static Material SharedRadialMaterial
        {
            get
            {
                if (_sharedRadialMaterial == null)
                {
                    _sharedRadialMaterial = CreateSoftTexturedMaterial("PL_WorldEvents_SoftRadial", EnsureSoftRadialTexture(), additive: false);
                }
                return _sharedRadialMaterial;
            }
        }

        public static Material SharedLitMaterial
        {
            get
            {
                if (_sharedLitMaterial == null)
                {
                    _sharedLitMaterial = CreateSharedMaterial(PresentationMaterialUse.Lit, "PL_WorldEvents_Lit", -1);
                }
                return _sharedLitMaterial;
            }
        }

        /// <summary>Clamps any threat telegraph duration to at least <see cref="MinThreatTelegraphSeconds"/> (0.8 s).</summary>
        public static float ClampTelegraphSeconds(float requestedSeconds)
        {
            if (float.IsNaN(requestedSeconds) || requestedSeconds < MinThreatTelegraphSeconds)
            {
                return MinThreatTelegraphSeconds;
            }
            return requestedSeconds;
        }

        /// <summary>Clamps any flicker/pulse frequency to [0, <see cref="MaxPulseHz"/>] (3.0 Hz).</summary>
        public static float ClampPulseHz(float requestedHz)
        {
            if (float.IsNaN(requestedHz) || requestedHz <= 0f)
            {
                return 0f;
            }
            return requestedHz > MaxPulseHz ? MaxPulseHz : requestedHz;
        }

        /// <summary>
        /// Evaluates a normalized [0, 1] pulse strictly capped at <see cref="MaxPulseHz"/>.
        /// Under <paramref name="flashReduced"/> returns a completely static 0.5 value.
        /// </summary>
        public static float EvaluatePulse01(double nowSeconds, float requestedHz, bool flashReduced)
        {
            if (flashReduced)
            {
                return 0.5f;
            }
            float hz = ClampPulseHz(requestedHz);
            if (hz <= 0f)
            {
                return 0.5f;
            }
            return 0.5f + 0.5f * Mathf.Sin((float)(nowSeconds * hz * 2.0 * Math.PI));
        }

        /// <summary>Scales alpha when accessibility flash reduction is active.</summary>
        public static float ApplyFlashAlpha(float alpha, bool flashReduced)
        {
            return flashReduced ? alpha * VfxPool.FlashReducedAlphaScale : alpha;
        }

        /// <summary>Applies color via the single shared MaterialPropertyBlock (never clones material).</summary>
        public static void ApplyColor(Renderer renderer, Color color)
        {
            if (renderer == null)
            {
                return;
            }
            MaterialPropertyBlock mpb = SharedMpb;
            mpb.Clear();
            mpb.SetColor(ColorId, color);
            mpb.SetColor(BaseColorId, color);
            renderer.SetPropertyBlock(mpb);
        }

        /// <summary>Applies color and optional HDR emission via the single shared MaterialPropertyBlock.</summary>
        public static void ApplyColor(Renderer renderer, Color color, Color emissionColor)
        {
            if (renderer == null)
            {
                return;
            }
            MaterialPropertyBlock mpb = SharedMpb;
            mpb.Clear();
            mpb.SetColor(ColorId, color);
            mpb.SetColor(BaseColorId, color);
            mpb.SetColor(EmissionColorId, emissionColor);
            renderer.SetPropertyBlock(mpb);
        }

        /// <summary>Creates a collider-free visual object parented under <paramref name="parent"/> (defaults to EventsRoot).</summary>
        public static GameObject CreateVisualObject(string name, Mesh mesh, Material material, Color color, Transform parent = null)
        {
            var go = new GameObject(name);
            if (!Application.isPlaying)
            {
                go.hideFlags = HideFlags.DontSave;
            }
            go.transform.SetParent(parent != null ? parent : EventsRoot, false);

            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;

            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = material != null ? material : SharedTransparentMaterial;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            ApplyColor(mr, color);
            return go;
        }

        /// <summary>Cached flat XZ ring mesh (unit outer radius = 1, inner radius = 0.78).</summary>
        public static Mesh GetRingMesh(int segments = 32, float innerRadius = 0.78f, float outerRadius = 1.0f)
        {
            if (segments == 32 && Mathf.Approximately(innerRadius, 0.78f) && Mathf.Approximately(outerRadius, 1.0f))
            {
                if (_ringMesh == null)
                {
                    _ringMesh = BuildRingMesh(32, 0.78f, 1.0f);
                }
                return _ringMesh;
            }

            int key = (segments << 16) ^ Mathf.RoundToInt(innerRadius * 1000f) ^ (Mathf.RoundToInt(outerRadius * 1000f) << 8);
            if (CustomRingMeshes.TryGetValue(key, out Mesh cached) && cached != null)
            {
                return cached;
            }
            Mesh built = BuildRingMesh(Mathf.Clamp(segments, 8, 64), Mathf.Clamp(innerRadius, 0.05f, 0.98f), Mathf.Max(0.1f, outerRadius));
            CustomRingMeshes[key] = built;
            return built;
        }

        /// <summary>Cached flat XZ disc mesh (unit radius = 1).</summary>
        public static Mesh GetDiscMesh()
        {
            if (_discMesh == null)
            {
                _discMesh = BuildDiscMesh(24);
            }
            return _discMesh;
        }

        /// <summary>Cached open tapered vertical cylinder mesh (height 1, base at y=0, top at y=1).</summary>
        public static Mesh GetCylinderMesh()
        {
            if (_cylinderMesh == null)
            {
                _cylinderMesh = BuildCylinderMesh(16, 0.55f, 1.0f);
            }
            return _cylinderMesh;
        }

        /// <summary>Cached unit cube mesh centered at origin (side length = 1).</summary>
        public static Mesh GetBoxMesh()
        {
            if (_boxMesh == null)
            {
                _boxMesh = BuildBoxMesh();
            }
            return _boxMesh;
        }

        /// <summary>Cached lightweight low-poly icosphere/octa-shell mesh (radius = 0.5).</summary>
        public static Mesh GetSphereShellMesh()
        {
            if (_sphereShellMesh == null)
            {
                _sphereShellMesh = BuildOctaSphereMesh(0.5f, 12, 8);
            }
            return _sphereShellMesh;
        }

        /// <summary>Destroys a Unity object cleanly in both Play Mode and Edit Mode.</summary>
        public static void DestroyObjectSafe(Object obj)
        {
            if (obj == null)
            {
                return;
            }
            if (Application.isPlaying)
            {
                Object.Destroy(obj);
            }
            else
            {
                Object.DestroyImmediate(obj);
            }
        }

        /// <summary>Destroys [WorldEvents] root if no child visual objects remain.</summary>
        public static void DestroyEventsRootIfEmpty()
        {
            if (_eventsRoot != null && _eventsRoot.transform.childCount == 0)
            {
                DestroyObjectSafe(_eventsRoot);
                _eventsRoot = null;
            }
        }

        /// <summary>Destroys [WorldEvents] root immediately.</summary>
        public static void DestroyEventsRoot()
        {
            if (_eventsRoot != null)
            {
                DestroyObjectSafe(_eventsRoot);
                _eventsRoot = null;
            }
        }

        /// <summary>Releases all shared materials, MPB, and cached procedural meshes.</summary>
        public static void ReleaseSharedResources()
        {
            _prefabLoadGeneration++;
            if (_runtimePrefabSource != null)
            {
                for (int i = 0; i < OwnedRuntimePrefabs.Count; i++)
                {
                    if (OwnedRuntimePrefabs[i] != null)
                    {
                        _runtimePrefabSource.Release(OwnedRuntimePrefabs[i]);
                    }
                }
            }
            OwnedRuntimePrefabs.Clear();
            _runtimePrefabSource = null;
            FormalPrefabInFlight.Clear();

            DestroyObjectSafe(_sharedTransparentMaterial);
            DestroyObjectSafe(_sharedUnlitMaterial);
            DestroyObjectSafe(_sharedGlowMaterial);
            DestroyObjectSafe(_sharedBeamMaterial);
            DestroyObjectSafe(_sharedRadialMaterial);
            DestroyObjectSafe(_sharedLitMaterial);
            DestroyObjectSafe(_softBeamTex);
            DestroyObjectSafe(_softRadialTex);
            _sharedTransparentMaterial = null;
            _sharedUnlitMaterial = null;
            _sharedGlowMaterial = null;
            _sharedBeamMaterial = null;
            _sharedRadialMaterial = null;
            _sharedLitMaterial = null;
            _softBeamTex = null;
            _softRadialTex = null;
            _sharedMpb = null;

            DestroyObjectSafe(_ringMesh);
            DestroyObjectSafe(_discMesh);
            DestroyObjectSafe(_cylinderMesh);
            DestroyObjectSafe(_boxMesh);
            DestroyObjectSafe(_sphereShellMesh);
            _ringMesh = null;
            _discMesh = null;
            _cylinderMesh = null;
            _boxMesh = null;
            _sphereShellMesh = null;

            foreach (Mesh m in CustomRingMeshes.Values)
            {
                DestroyObjectSafe(m);
            }
            CustomRingMeshes.Clear();
            FormalPrefabCache.Clear();
        }

        private static Material CreateSoftTexturedMaterial(string matName, Texture2D tex, bool additive)
        {
            Shader shader = PresentationMaterials.FindSoftParticleShader();
            var mat = new Material(shader)
            {
                name = matName,
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                color = Color.white,
                renderQueue = (int)RenderQueue.Transparent,
            };
            if (mat.HasProperty("_BaseMap"))
            {
                mat.SetTexture("_BaseMap", tex);
            }
            if (mat.HasProperty("_SrcBlend"))
            {
                mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            }
            if (mat.HasProperty("_DstBlend"))
            {
                mat.SetFloat("_DstBlend", (float)(additive ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            }
            return mat;
        }

        private static Texture2D EnsureSoftBeamTexture()
        {
            if (_softBeamTex != null)
            {
                return _softBeamTex;
            }
            const int w = 32;
            const int h = 64;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, true)
            {
                name = "PL_EventSoftBeamTex",
                wrapModeU = TextureWrapMode.Repeat,
                wrapModeV = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
            };
            var px = new Color[w * h];
            for (int y = 0; y < h; y++)
            {
                float v = y / (float)(h - 1);
                // 底部 0..0.12 柔和渐入，中段通透，顶部 0.35..1.0 平滑消散至 0
                float bottomFade = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(v / 0.12f));
                float topFade = Mathf.Pow(1f - Mathf.SmoothStep(0.28f, 1f, v), 1.7f);
                float vAlpha = bottomFade * topFade;
                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)w;
                    float streak = 0.72f + 0.28f * Mathf.Sin(u * Mathf.PI * 6f);
                    px[y * w + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(vAlpha * streak));
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            _softBeamTex = tex;
            return tex;
        }

        private static Texture2D EnsureSoftRadialTexture()
        {
            if (_softRadialTex != null)
            {
                return _softRadialTex;
            }
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, true)
            {
                name = "PL_EventSoftRadialTex",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
            };
            var px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = (y / (float)(size - 1)) * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float dx = (x / (float)(size - 1)) * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(1f - r);
                    a = a * a * (3f - 2f * a);
                    px[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            _softRadialTex = tex;
            return tex;
        }

        private static Material CreateSharedMaterial(PresentationMaterialUse use, string matName, int renderQueue)
        {
            Shader shader = PresentationMaterials.FindShader(use);
            var mat = new Material(shader)
            {
                name = matName,
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                color = Color.white,
            };
            if (renderQueue >= 0)
            {
                mat.renderQueue = renderQueue;
            }
            return mat;
        }

        private static Mesh BuildRingMesh(int segments, float innerR, float outerR)
        {
            var mesh = new Mesh { name = "PL_EventRing", hideFlags = HideFlags.DontSave };
            int vertCount = segments * 2;
            var verts = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var norms = new Vector3[vertCount];
            var tris = new int[segments * 6];

            for (int i = 0; i < segments; i++)
            {
                float u = i / (float)segments;
                float angle = u * Mathf.PI * 2f;
                float c = Mathf.Cos(angle);
                float s = Mathf.Sin(angle);
                int vi = i * 2;
                verts[vi] = new Vector3(c * innerR, 0f, s * innerR);
                verts[vi + 1] = new Vector3(c * outerR, 0f, s * outerR);
                uvs[vi] = new Vector2(u, 0f);
                uvs[vi + 1] = new Vector2(u, 1f);
                norms[vi] = Vector3.up;
                norms[vi + 1] = Vector3.up;

                int next = ((i + 1) % segments) * 2;
                int ti = i * 6;
                tris[ti] = vi;
                tris[ti + 1] = vi + 1;
                tris[ti + 2] = next + 1;
                tris[ti + 3] = vi;
                tris[ti + 4] = next + 1;
                tris[ti + 5] = next;
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildDiscMesh(int segments)
        {
            var mesh = new Mesh { name = "PL_EventDisc", hideFlags = HideFlags.DontSave };
            var verts = new Vector3[segments + 1];
            var uvs = new Vector2[segments + 1];
            var norms = new Vector3[segments + 1];
            var tris = new int[segments * 3];

            verts[0] = Vector3.zero;
            uvs[0] = new Vector2(0.5f, 0.5f);
            norms[0] = Vector3.up;
            for (int i = 0; i < segments; i++)
            {
                float angle = (i / (float)segments) * Mathf.PI * 2f;
                float c = Mathf.Cos(angle);
                float s = Mathf.Sin(angle);
                verts[i + 1] = new Vector3(c, 0f, s);
                uvs[i + 1] = new Vector2(0.5f + c * 0.5f, 0.5f + s * 0.5f);
                norms[i + 1] = Vector3.up;
                int ti = i * 3;
                int next = (i + 1) % segments + 1;
                tris[ti] = 0;
                tris[ti + 1] = next;
                tris[ti + 2] = i + 1;
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildCylinderMesh(int segments, float bottomR, float topR)
        {
            var mesh = new Mesh { name = "PL_EventColumn", hideFlags = HideFlags.DontSave };
            int vertCount = segments * 2;
            var verts = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var norms = new Vector3[vertCount];
            var tris = new int[segments * 6];

            for (int i = 0; i < segments; i++)
            {
                float u = i / (float)segments;
                float angle = u * Mathf.PI * 2f;
                float c = Mathf.Cos(angle);
                float s = Mathf.Sin(angle);
                int vi = i * 2;
                verts[vi] = new Vector3(c * bottomR, 0f, s * bottomR);
                verts[vi + 1] = new Vector3(c * topR, 1f, s * topR);
                uvs[vi] = new Vector2(u, 0f);
                uvs[vi + 1] = new Vector2(u, 1f);
                var n = new Vector3(c, 0f, s);
                norms[vi] = n;
                norms[vi + 1] = n;

                int next = ((i + 1) % segments) * 2;
                int ti = i * 6;
                tris[ti] = vi;
                tris[ti + 1] = next;
                tris[ti + 2] = next + 1;
                tris[ti + 3] = vi;
                tris[ti + 4] = next + 1;
                tris[ti + 5] = vi + 1;
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildBoxMesh()
        {
            var mesh = new Mesh { name = "PL_EventBox", hideFlags = HideFlags.DontSave };
            Vector3[] verts =
            {
                // Front
                new Vector3(-0.5f, -0.5f,  0.5f), new Vector3( 0.5f, -0.5f,  0.5f),
                new Vector3( 0.5f,  0.5f,  0.5f), new Vector3(-0.5f,  0.5f,  0.5f),
                // Back
                new Vector3( 0.5f, -0.5f, -0.5f), new Vector3(-0.5f, -0.5f, -0.5f),
                new Vector3(-0.5f,  0.5f, -0.5f), new Vector3( 0.5f,  0.5f, -0.5f),
                // Top
                new Vector3(-0.5f,  0.5f,  0.5f), new Vector3( 0.5f,  0.5f,  0.5f),
                new Vector3( 0.5f,  0.5f, -0.5f), new Vector3(-0.5f,  0.5f, -0.5f),
                // Bottom
                new Vector3(-0.5f, -0.5f, -0.5f), new Vector3( 0.5f, -0.5f, -0.5f),
                new Vector3( 0.5f, -0.5f,  0.5f), new Vector3(-0.5f, -0.5f,  0.5f),
                // Right
                new Vector3( 0.5f, -0.5f,  0.5f), new Vector3( 0.5f, -0.5f, -0.5f),
                new Vector3( 0.5f,  0.5f, -0.5f), new Vector3( 0.5f,  0.5f,  0.5f),
                // Left
                new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(-0.5f, -0.5f,  0.5f),
                new Vector3(-0.5f,  0.5f,  0.5f), new Vector3(-0.5f,  0.5f, -0.5f),
            };
            var tris = new int[36];
            for (int f = 0; f < 6; f++)
            {
                int vi = f * 4;
                int ti = f * 6;
                tris[ti] = vi;
                tris[ti + 1] = vi + 2;
                tris[ti + 2] = vi + 1;
                tris[ti + 3] = vi;
                tris[ti + 4] = vi + 3;
                tris[ti + 5] = vi + 2;
            }
            mesh.vertices = verts;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildOctaSphereMesh(float radius, int lonSegs, int latSegs)
        {
            var mesh = new Mesh { name = "PL_EventSphere", hideFlags = HideFlags.DontSave };
            int rowStride = lonSegs + 1;
            var verts = new Vector3[(latSegs + 1) * rowStride];
            var norms = new Vector3[verts.Length];
            var tris = new int[latSegs * lonSegs * 6];

            for (int lat = 0; lat <= latSegs; lat++)
            {
                float v = lat / (float)latSegs;
                float phi = v * Mathf.PI;
                float sinPhi = Mathf.Sin(phi);
                float cosPhi = Mathf.Cos(phi);
                for (int lon = 0; lon <= lonSegs; lon++)
                {
                    float u = lon / (float)lonSegs;
                    float theta = u * Mathf.PI * 2f;
                    var dir = new Vector3(sinPhi * Mathf.Cos(theta), cosPhi, sinPhi * Mathf.Sin(theta));
                    int idx = lat * rowStride + lon;
                    verts[idx] = dir * radius;
                    norms[idx] = dir;
                }
            }

            int ti = 0;
            for (int lat = 0; lat < latSegs; lat++)
            {
                for (int lon = 0; lon < lonSegs; lon++)
                {
                    int cur = lat * rowStride + lon;
                    int next = cur + rowStride;
                    tris[ti++] = cur;
                    tris[ti++] = next + 1;
                    tris[ti++] = cur + 1;
                    tris[ti++] = cur;
                    tris[ti++] = next;
                    tris[ti++] = next + 1;
                }
            }

            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
