using System;
using System.Collections.Generic;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    public enum TrimEdgeClass : byte
    {
        Cliff = 0,
        LowCliff = 1,
        Coast = 2,
        Ramp = 3,
        Road = 4,
        CoverWall = 5,
    }

    /// <summary>6 态对称原型（16 态 Marching Squares 旋转折叠至此 6 态，减少 60% 建模量）。</summary>
    public enum TrimCanonicalShape : byte
    {
        Empty = 0,
        EndCap = 1,
        Straight = 2,
        Corner = 3,
        TJunction = 4,
        Cross = 5,
    }

    [Serializable]
    public struct TrimRuleEntry
    {
        public TrimEdgeClass EdgeClass;
        public TrimCanonicalShape Shape;
        public Mesh[] VariantMeshes;
        public Material Material;
        public float SinkOffsetY;
        public float MaxScaleJitter;
    }

    [Serializable]
    public struct PropScatterRule
    {
        public byte BiomeId;
        public byte TerrainCode;
        public byte HazardMin;
        public byte HazardMax;
        public byte LodTier; // 0=L0碎屑, 1=L1中景, 2=L2大件
        public string CatalogSlotId;
        public Mesh Mesh;
        public Material Material;
        public float Weight;
        public float MinSpacingM;
        public float MinScale;
        public float MaxScale;
        public byte WhiteboxKind;
    }

    [Serializable]
    public struct LandmarkCatalogEntry
    {
        public string SemanticTag;
        public byte BiomeId;
        public GameObject Prefab;
        public string YooAssetLocation;
        public byte FallbackWhiteboxKind;
    }

    [Serializable]
    public struct DecalCatalogEntry
    {
        public byte MarkKind;
        public Material Material;
        public float FeatherWidthMeters;
        public float DurationSeconds;
    }

    [CreateAssetMenu(fileName = "planet_new_artpack", menuName = "BinGames/地形/星球美术总包 (PlanetArtPack)")]
    public sealed class PlanetArtPack : ScriptableObject
    {
        public string PlanetId = "earth";
        public int SchemaVersion = 1;
        public Texture2DArray AlbedoHeightArray;
        public Texture2DArray NormalSmoothAoArray;
        public Texture2D BiomeTerrainLut;
        public Material GroundMaterialTemplate;
        public Material WaterMaterialTemplate;
        public PlanetAtmosphereProfile Atmosphere = new PlanetAtmosphereProfile
        {
            DayFogColor = new Color(0.58f, 0.62f, 0.66f, 1f),
            NightFogColor = new Color(0.08f, 0.11f, 0.16f, 1f),
            SunriseAngleDeg = 18f,
            NoonAngleDeg = 62f,
            SunsetAngleDeg = 20f,
            MinEmissionRatioAtNight = 0.92f,
        };
        public BiomeVisualKit[] Biomes = Array.Empty<BiomeVisualKit>();
        public TerrainTileSet SharedTrimSet;
        public PropScatterLibrary SharedScatter;
        public DecalVisualLibrary Decals;
        public LandmarkVisualCatalog Landmarks;
        public WhiteboxFallbackKit Whitebox;
    }

    [CreateAssetMenu(fileName = "biome_kit", menuName = "BinGames/地形/生态视觉套件 (BiomeVisualKit)")]
    public sealed class BiomeVisualKit : ScriptableObject
    {
        public byte BiomeId;
        public string BiomeSlug = "return_valley";
        public BiomeAtmosphereOverride AtmosphereOverride = new BiomeAtmosphereOverride
        {
            FogTint = Color.white,
            BlendDurationSeconds = 2.0f,
        };
        public TerrainTileSet TrimOverride;
        public PropScatterLibrary ScatterOverride;
        public Color BiomeTintMultiplier = Color.white;
        public float WetnessBias;
        public float HazardVisualIntensity = 1f;
    }

    [CreateAssetMenu(fileName = "terrain_tileset", menuName = "BinGames/地形/模块化边缘库 (TerrainTileSet)")]
    public sealed class TerrainTileSet : ScriptableObject
    {
        public TrimRuleEntry[] Rules = Array.Empty<TrimRuleEntry>();
    }

    [CreateAssetMenu(fileName = "prop_scatter_lib", menuName = "BinGames/地形/散点资产库 (PropScatterLibrary)")]
    public sealed class PropScatterLibrary : ScriptableObject
    {
        public PropScatterRule[] Rules = Array.Empty<PropScatterRule>();
    }

    [CreateAssetMenu(fileName = "decal_visual_lib", menuName = "BinGames/地形/战痕贴花库 (DecalVisualLibrary)")]
    public sealed class DecalVisualLibrary : ScriptableObject
    {
        public DecalCatalogEntry[] Entries = Array.Empty<DecalCatalogEntry>();
    }

    [CreateAssetMenu(fileName = "landmark_catalog", menuName = "BinGames/地形/地标目录 (LandmarkVisualCatalog)")]
    public sealed class LandmarkVisualCatalog : ScriptableObject
    {
        public LandmarkCatalogEntry[] Entries = Array.Empty<LandmarkCatalogEntry>();
    }

    [CreateAssetMenu(fileName = "whitebox_fallback_kit", menuName = "BinGames/地形/白盒兜底包 (WhiteboxFallbackKit)")]
    public sealed class WhiteboxFallbackKit : ScriptableObject
    {
        public Material WhiteboxGroundMaterial;
        public Material WhiteboxWaterMaterial;
        public Material WhiteboxTrimMaterial;
        public Material WhiteboxDecalMaterial;
        public Mesh WhiteboxBlockMesh;
        public Mesh WhiteboxDebrisMesh;
        public Color[] BiomeFallbackTints =
        {
            new Color(0.55f, 0.58f, 0.52f, 1f),
            new Color(0.46f, 0.48f, 0.52f, 1f),
            new Color(0.52f, 0.44f, 0.40f, 1f),
            new Color(0.42f, 0.52f, 0.50f, 1f),
            new Color(0.48f, 0.42f, 0.46f, 1f),
            new Color(0.82f, 0.80f, 0.76f, 1f),
            new Color(0.50f, 0.50f, 0.48f, 1f),
            new Color(0.32f, 0.46f, 0.56f, 1f),
        };
    }

    /// <summary>
    /// 三级自动白盒降级主题解析器：
    /// 1) feature-art-catalog 热覆写回调；
    /// 2) PlanetArtPack / BiomeVisualKit 正式资产（并校验禁 Standard Shader）；
    /// 3) WhiteboxFallbackKit 程序兜底（缺失去重单次 Warning，0 报错、0 品红）。
    /// </summary>
    public sealed class TerrainVisualThemeResolver : ITerrainVisualTheme
    {
        public delegate bool HotOverrideLookup(string slotId, out Mesh mesh, out Material mat, out GameObject prefab);

        private readonly PlanetArtPack _pack;
        private readonly HotOverrideLookup _hotLookup;
        private readonly HashSet<string> _warnedKeys = new HashSet<string>(StringComparer.Ordinal);

        public string PlanetId { get; }
        public TerrainVisualMode Mode { get; private set; }
        public GroundSplatRuntimeData GroundSplat { get; }
        public PlanetAtmosphereProfile Atmosphere { get; }

        public TerrainVisualThemeResolver(string planetId, PlanetArtPack pack, TerrainVisualMode mode, HotOverrideLookup hotLookup = null)
        {
            PlanetId = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            _pack = pack;
            _hotLookup = hotLookup;

            bool hasFormalGround = pack != null &&
                                   pack.AlbedoHeightArray != null &&
                                   pack.GroundMaterialTemplate != null &&
                                   IsUrpCompatibleMaterial(pack.GroundMaterialTemplate);

            Mode = (mode == TerrainVisualMode.Formal && !hasFormalGround) ? TerrainVisualMode.Whitebox : mode;
            if (mode == TerrainVisualMode.Formal && !hasFormalGround)
            {
                WarnOnce("ground_fallback", $"[TerrainVisual] 星球 {PlanetId} 缺少合规 URP GroundSplat，自动降级为白盒模式。");
            }

            GroundSplat = new GroundSplatRuntimeData
            {
                AlbedoHeightArray = pack != null ? pack.AlbedoHeightArray : null,
                NormalSmoothAoArray = pack != null ? pack.NormalSmoothAoArray : null,
                BiomeTerrainLut = pack != null ? pack.BiomeTerrainLut : null,
                GroundMaterial = hasFormalGround ? pack.GroundMaterialTemplate : pack?.Whitebox?.WhiteboxGroundMaterial,
                WaterMaterial = (pack != null && IsUrpCompatibleMaterial(pack.WaterMaterialTemplate))
                    ? pack.WaterMaterialTemplate
                    : pack?.Whitebox?.WhiteboxWaterMaterial,
            };

            Atmosphere = pack != null
                ? pack.Atmosphere
                : new PlanetAtmosphereProfile
                {
                    DayFogColor = new Color(0.58f, 0.62f, 0.66f, 1f),
                    NightFogColor = new Color(0.08f, 0.11f, 0.16f, 1f),
                    SunriseAngleDeg = 18f,
                    NoonAngleDeg = 62f,
                    SunsetAngleDeg = 20f,
                    MinEmissionRatioAtNight = 0.92f,
                };
        }

        public void SetMode(TerrainVisualMode mode)
        {
            Mode = mode;
        }

        public bool TryResolveBiomeTint(byte biomeId, out Color tint, out BiomeAtmosphereOverride atmosphereOverride)
        {
            if (_pack != null && _pack.Biomes != null)
            {
                for (int i = 0; i < _pack.Biomes.Length; i++)
                {
                    BiomeVisualKit kit = _pack.Biomes[i];
                    if (kit != null && kit.BiomeId == biomeId)
                    {
                        tint = kit.BiomeTintMultiplier;
                        atmosphereOverride = kit.AtmosphereOverride;
                        return true;
                    }
                }
            }

            Color[] fallbacks = _pack?.Whitebox?.BiomeFallbackTints;
            tint = (fallbacks != null && fallbacks.Length > 0)
                ? fallbacks[biomeId % fallbacks.Length]
                : new Color(0.52f, 0.54f, 0.50f, 1f);
            atmosphereOverride = new BiomeAtmosphereOverride { FogTint = Color.white, BlendDurationSeconds = 2.0f };
            return false;
        }

        public bool TryResolveTrim(byte edgeClass, byte mask16, uint seedHash, out TrimRenderEntry entry)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null && _pack.SharedTrimSet != null && _pack.SharedTrimSet.Rules != null)
            {
                TrimCanonicalShape shape = FoldMaskToCanonical(mask16);
                foreach (TrimRuleEntry rule in _pack.SharedTrimSet.Rules)
                {
                    if ((byte)rule.EdgeClass == edgeClass && rule.Shape == shape &&
                        rule.VariantMeshes != null && rule.VariantMeshes.Length > 0 &&
                        IsUrpCompatibleMaterial(rule.Material))
                    {
                        Mesh m = rule.VariantMeshes[(int)(seedHash % (uint)rule.VariantMeshes.Length)];
                        if (m != null)
                        {
                            entry = new TrimRenderEntry
                            {
                                Mesh = m,
                                Material = rule.Material,
                                SinkOffsetY = rule.SinkOffsetY,
                                MaxScaleJitter = rule.MaxScaleJitter,
                                IsWhiteboxFallback = false,
                            };
                            return true;
                        }
                    }
                }
            }

            WarnOnce($"trim_{edgeClass}", $"[TerrainVisual] 星球 {PlanetId} Trim(edgeClass={edgeClass}) 缺失或未合规，降级白盒。");
            entry = new TrimRenderEntry
            {
                Mesh = _pack?.Whitebox?.WhiteboxBlockMesh,
                Material = _pack?.Whitebox?.WhiteboxTrimMaterial,
                SinkOffsetY = -0.35f,
                MaxScaleJitter = 0f,
                IsWhiteboxFallback = true,
            };
            return false;
        }

        public bool TryResolveScatterPool(byte biomeId, byte terrainCode, byte hazard, out ScatterPoolBlob blob)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null && _pack.SharedScatter != null && _pack.SharedScatter.Rules != null)
            {
                for (int i = 0; i < _pack.SharedScatter.Rules.Length; i++)
                {
                    PropScatterRule rule = _pack.SharedScatter.Rules[i];
                    if (rule.BiomeId == biomeId && rule.TerrainCode == terrainCode && hazard >= rule.HazardMin && hazard <= rule.HazardMax)
                    {
                        if (_hotLookup != null && !string.IsNullOrEmpty(rule.CatalogSlotId) &&
                            _hotLookup(rule.CatalogSlotId, out Mesh hotMesh, out Material hotMat, out _) &&
                            hotMesh != null && IsUrpCompatibleMaterial(hotMat))
                        {
                            blob = new ScatterPoolBlob
                            {
                                Meshes = new[] { hotMesh },
                                Material = hotMat,
                                MinSpacingMeters = rule.MinSpacingM,
                                MinScale = rule.MinScale,
                                MaxScale = rule.MaxScale,
                                IsWhiteboxFallback = false,
                            };
                            return true;
                        }
                        if (rule.Mesh != null && IsUrpCompatibleMaterial(rule.Material))
                        {
                            blob = new ScatterPoolBlob
                            {
                                Meshes = new[] { rule.Mesh },
                                Material = rule.Material,
                                MinSpacingMeters = rule.MinSpacingM,
                                MinScale = rule.MinScale,
                                MaxScale = rule.MaxScale,
                                IsWhiteboxFallback = false,
                            };
                            return true;
                        }
                    }
                }
            }

            blob = new ScatterPoolBlob
            {
                Meshes = _pack?.Whitebox?.WhiteboxDebrisMesh != null ? new[] { _pack.Whitebox.WhiteboxDebrisMesh } : Array.Empty<Mesh>(),
                Material = _pack?.Whitebox?.WhiteboxTrimMaterial,
                MinSpacingMeters = 2.0f,
                MinScale = 0.85f,
                MaxScale = 1.15f,
                IsWhiteboxFallback = true,
            };
            return false;
        }

        public bool TryResolveLandmark(string semanticTag, byte biomeId, out LandmarkVisualEntry entry)
        {
            if (Mode != TerrainVisualMode.Whitebox && !string.IsNullOrEmpty(semanticTag))
            {
                if (_hotLookup != null && _hotLookup(semanticTag, out _, out _, out GameObject hotPrefab) && hotPrefab != null)
                {
                    entry = new LandmarkVisualEntry { Prefab = hotPrefab, IsWhiteboxFallback = false };
                    return true;
                }
                if (_pack != null && _pack.Landmarks != null && _pack.Landmarks.Entries != null)
                {
                    foreach (LandmarkCatalogEntry item in _pack.Landmarks.Entries)
                    {
                        if (item.SemanticTag == semanticTag && item.BiomeId == biomeId && (item.Prefab != null || !string.IsNullOrEmpty(item.YooAssetLocation)))
                        {
                            entry = new LandmarkVisualEntry
                            {
                                Prefab = item.Prefab,
                                YooAssetLocation = item.YooAssetLocation,
                                FallbackWhiteboxKind = item.FallbackWhiteboxKind,
                                IsWhiteboxFallback = false,
                            };
                            return true;
                        }
                    }
                }
            }

            WarnOnce($"lm_{semanticTag}_{biomeId}", $"[TerrainVisual] 星球 {PlanetId} 地标 {semanticTag} (biome={biomeId}) 降级白盒占位。");
            entry = new LandmarkVisualEntry
            {
                Prefab = null,
                FallbackWhiteboxKind = 0,
                IsWhiteboxFallback = true,
            };
            return false;
        }

        public bool TryResolveDecal(byte markKind, out DecalRenderEntry entry)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null && _pack.Decals != null && _pack.Decals.Entries != null)
            {
                foreach (DecalCatalogEntry item in _pack.Decals.Entries)
                {
                    if (item.MarkKind == markKind && IsUrpCompatibleMaterial(item.Material))
                    {
                        entry = new DecalRenderEntry
                        {
                            Material = item.Material,
                            FeatherWidthMeters = item.FeatherWidthMeters,
                            DurationSeconds = item.DurationSeconds,
                            IsWhiteboxFallback = false,
                        };
                        return true;
                    }
                }
            }

            entry = new DecalRenderEntry
            {
                Material = _pack?.Whitebox?.WhiteboxDecalMaterial,
                FeatherWidthMeters = 0.4f,
                DurationSeconds = 20f,
                IsWhiteboxFallback = true,
            };
            return false;
        }

        public static TrimCanonicalShape FoldMaskToCanonical(byte mask16)
        {
            int m = mask16 & 0x0F;
            int bits = ((m & 1) != 0 ? 1 : 0) + ((m & 2) != 0 ? 1 : 0) + ((m & 4) != 0 ? 1 : 0) + ((m & 8) != 0 ? 1 : 0);
            switch (bits)
            {
                case 0: return TrimCanonicalShape.Empty;
                case 1: return TrimCanonicalShape.EndCap;
                case 2: return (m == 5 || m == 10) ? TrimCanonicalShape.Straight : TrimCanonicalShape.Corner;
                case 3: return TrimCanonicalShape.TJunction;
                default: return TrimCanonicalShape.Cross;
            }
        }

        private static bool IsUrpCompatibleMaterial(Material mat)
        {
            if (mat == null || mat.shader == null) return false;
            string sname = mat.shader.name;
            if (string.IsNullOrEmpty(sname)) return false;
            if (sname == "Standard" || sname.StartsWith("Legacy Shaders/", StringComparison.Ordinal)) return false;
            return true;
        }

        private void WarnOnce(string key, string message)
        {
            if (_warnedKeys.Add(key))
            {
                Debug.LogWarning(message);
            }
        }
    }
}
