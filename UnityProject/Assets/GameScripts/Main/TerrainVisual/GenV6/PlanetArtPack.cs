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

    /// <summary>
    /// 模块化边缘对称原型：
    /// - 0..5 保留原 6 态（16 态 Marching Squares 折叠，兼容既有 FoldMaskToCanonical 与回归单测）；
    /// - 6..8 追加 Dual-Grid 内外拐角与斜坡翼（区分外凸角/内凹角/斜坡口）。
    /// </summary>
    public enum TrimCanonicalShape : byte
    {
        Empty = 0,
        EndCap = 1,
        Straight = 2,
        Corner = 3,
        TJunction = 4,
        Cross = 5,
        OuterCorner = 6,
        InnerCorner = 7,
        RampWing = 8,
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
        /// <summary>地标建筑本地连续碰撞圆 (x=dx, y=dz, z=radius米，避开主街，供 TerrainV6ObstacleBridge 零 MeshCollider 注入)。</summary>
        public Vector3[] LocalColliderCircles;
        /// <summary>可选静态合批网格与材质（非空时可直接走 RenderMeshIndirect 间接合批）。</summary>
        public Mesh StaticBatchMesh;
        public Material StaticBatchMaterial;
    }

    [Serializable]
    public struct DecalCatalogEntry
    {
        public byte MarkKind;
        public Material Material;
        public float FeatherWidthMeters;
        public float DurationSeconds;
    }

    /// <summary>
    /// 星球暖金斜射光、三色环境光与晴天远景雾扩展色温配置（与 ITerrainVisualTheme.PlanetAtmosphereProfile 互补）。
    /// </summary>
    [Serializable]
    public struct PlanetLightingPreset
    {
        public Color SunDayColor;
        public Color SunDuskColor;
        public Color SunNightColor;
        public float SunDayIntensity;
        public float SunNightIntensity;
        public float SunAzimuthStartDeg;
        public float SunAzimuthEndDeg;
        public Color AmbientSkyColor;
        public Color AmbientEquatorColor;
        public Color AmbientGroundColor;
        public float FogLinearStart;
        public float FogLinearEnd;
        public float AmbientDustAlpha;

        public static PlanetLightingPreset EarthGoldenSunset => new PlanetLightingPreset
        {
            SunDayColor = new Color(1.0f, 0.847f, 0.659f, 1.0f),      // #FFD8A8 暖金 4600K
            SunDuskColor = new Color(1.0f, 0.667f, 0.40f, 1.0f),      // #FFAA66 夕阳金橙
            SunNightColor = new Color(0.478f, 0.588f, 0.769f, 1.0f),  // #7A96C4 冷月蓝
            SunDayIntensity = 1.45f,
            SunNightIntensity = 0.26f,
            SunAzimuthStartDeg = 128f,
            SunAzimuthEndDeg = 148f,
            AmbientSkyColor = new Color(0.427f, 0.490f, 0.549f, 1.0f),     // #6D7D8C 冷灰青天顶
            AmbientEquatorColor = new Color(0.478f, 0.416f, 0.337f, 1.0f), // #7A6A56 暖沙赤道
            AmbientGroundColor = new Color(0.220f, 0.184f, 0.153f, 1.0f),  // #382F27 深褐地面
            FogLinearStart = 145f,
            FogLinearEnd = 310f,
            AmbientDustAlpha = 0.12f,
        };
    }

    [CreateAssetMenu(fileName = "planet_new_artpack", menuName = "BinGames/地形/星球美术总包 (PlanetArtPack)")]
    public sealed class PlanetArtPack : ScriptableObject
    {
        public string PlanetId = "earth";
        public int SchemaVersion = 2;
        public Texture2DArray AlbedoHeightArray;
        public Texture2DArray NormalSmoothAoArray;
        public Texture2D BiomeTerrainLut;
        public Material GroundMaterialTemplate;
        public Material WaterMaterialTemplate;

        [Header("双镜头三档多尺度地表纹理（可选，缺失时安全降级兼容旧包与白盒）")]
        /// <summary>近景肉鸽 6 层 2K 微细节反照率与置换高度阵列（sRGB BC7 + 12 Mips，供 POM 立体凹凸）。</summary>
        public Texture2DArray DetailAlbedoHeightArray;
        /// <summary>近景肉鸽 6 层 2K 微细节法线/光滑度/AO 阵列（Linear BC7 + 12 Mips）。</summary>
        public Texture2DArray DetailNormalSmoothAoArray;
        /// <summary>高空 RTS 2K 宏观大地貌脉络图（Linear RGBA：R风蚀沙脊/G草甸斑块/B干河冲积纹/A起伏调制）。</summary>
        public Texture2D MacroGeoTexture;

        [Header("暖金斜射光与氛围配置")]
        public PlanetAtmosphereProfile Atmosphere = new PlanetAtmosphereProfile
        {
            DayFogColor = new Color(0.780f, 0.706f, 0.600f, 1f),
            NightFogColor = new Color(0.08f, 0.11f, 0.16f, 1f),
            SunriseAngleDeg = 22f,
            NoonAngleDeg = 34f,
            SunsetAngleDeg = 18f,
            MinEmissionRatioAtNight = 0.92f,
        };
        public PlanetLightingPreset Lighting = PlanetLightingPreset.EarthGoldenSunset;

        [Header("间接实例化四类表现合批资产（对齐 TerrainPropInstance.AuxMeta）")]
        public Material CliffTrimMaterial;
        /// <summary>0=low_4m, 1=high_4m, 2=corner_out, 3=corner_in, 4=end_2m, 5=t_4m, 6=boulder_01。</summary>
        public Mesh[] CliffTrimArchetypeMeshes = Array.Empty<Mesh>();

        public Material RuinStampMaterial;
        /// <summary>起步废墟整块印章原型（ArchetypeVariant 0..N，兼容 Landmarks 目录）。</summary>
        public Mesh[] RuinStampMeshes = Array.Empty<Mesh>();

        public Material PropIndirectMaterial;
        /// <summary>草/灌木/藤蔓/树木专用风动与逆光透光材质（BinGames/Terrain/PlanetFoliageV6，未配置时回退 PropIndirectMaterial）。</summary>
        public Material FoliageIndirectMaterial;
        /// <summary>2K 轻吉卜力镂空植被材质（BinGames/Terrain/PlanetFoliageV6，_AlphaClip=1, _Cull=0, _GrassDistanceFade=0）。</summary>
        public Material FoliageAlphaMaterial;
        /// <summary>草原草海与河岸芦苇专用材质（BinGames/Terrain/PlanetFoliageV6，_GrassDistanceFade=1）。</summary>
        public Material GrassSeaMaterial;
        /// <summary>《突袭4》线性战地套件与战损残骸专用材质（BinGames/Terrain/PlanetPropIndirectV6）。</summary>
        public Material LinearPropMaterial;
        /// <summary>0=iron_sheet, 1=wood_frame, 2=barrel_crate, 3=tilted_lamp, 4=dry_scrub, 5=jungle_vine, 6=jungle_shrub, 7=jungle_tree。</summary>
        public Mesh[] ScatterArchetypeMeshes = Array.Empty<Mesh>();
        /// <summary>草海/芦苇原型网格（0=grass_meadow_patch, 1=shore_reeds）。</summary>
        public Mesh[] GrassArchetypeMeshes = Array.Empty<Mesh>();
        /// <summary>线性战地套件原型网格（0=road_barrier, 1=stone_wall, 2=sandbag_fence, 3=battle_wreck）。</summary>
        public Mesh[] LinearArchetypeMeshes = Array.Empty<Mesh>();

        [Header("英雄级废墟城市/草原河谷结构网格（桶 26..33，可空安全降级）")]
        public Mesh StoneArchBridgeMesh;
        public Mesh EarthRiverBankMesh;
        public Mesh UrbanViaductSpanMesh;
        public Mesh UrbanGantryCraneMesh;
        public Mesh UrbanPipeBridgeMesh;
        public Mesh UrbanOvergrowthAMesh;
        public Mesh UrbanOvergrowthBMesh;
        public Mesh RiverBoulderMesh;

        public Material DecalAtlasMaterial;
        public Mesh DecalQuadMesh;

        [Header("生态覆写与目录库")]
        public BiomeVisualKit[] Biomes = Array.Empty<BiomeVisualKit>();
        public TerrainTileSet SharedTrimSet;
        public PropScatterLibrary SharedScatter;
        public DecalVisualLibrary Decals;
        public LandmarkVisualCatalog Landmarks;
        public WhiteboxFallbackKit Whitebox;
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
        public PlanetLightingPreset LightingPreset { get; }
        public PlanetArtPack Pack => _pack;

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
                    DayFogColor = new Color(0.780f, 0.706f, 0.600f, 1f),
                    NightFogColor = new Color(0.08f, 0.11f, 0.16f, 1f),
                    SunriseAngleDeg = 22f,
                    NoonAngleDeg = 34f,
                    SunsetAngleDeg = 18f,
                    MinEmissionRatioAtNight = 0.92f,
                };

            LightingPreset = (pack != null && pack.Lighting.SunDayIntensity > 0.01f)
                ? pack.Lighting
                : PlanetLightingPreset.EarthGoldenSunset;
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
                : new Color(0.52f, 0.50f, 0.44f, 1f);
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

        /// <summary>按 AuxMeta 断崖原型下标 (0..6) 直接解析间接合批网格与材质。</summary>
        public bool TryResolveCliffTrimArchetype(int archetypeId, out Mesh mesh, out Material material)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null &&
                _pack.CliffTrimArchetypeMeshes != null &&
                archetypeId >= 0 && archetypeId < _pack.CliffTrimArchetypeMeshes.Length &&
                _pack.CliffTrimArchetypeMeshes[archetypeId] != null &&
                IsUrpCompatibleMaterial(_pack.CliffTrimMaterial))
            {
                mesh = _pack.CliffTrimArchetypeMeshes[archetypeId];
                material = _pack.CliffTrimMaterial;
                return true;
            }
            mesh = _pack?.Whitebox?.WhiteboxBlockMesh;
            material = _pack?.Whitebox?.WhiteboxTrimMaterial;
            return false;
        }

        /// <summary>按 AuxMeta 生态/崖脚散点下标 (0..7) 解析间接合批网格与材质（4..7 优先 FoliageAlphaMaterial → FoliageIndirectMaterial → PropIndirectMaterial）。</summary>
        public bool TryResolveScatterArchetype(int archetypeId, out Mesh mesh, out Material material)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null &&
                _pack.ScatterArchetypeMeshes != null &&
                archetypeId >= 0 && archetypeId < _pack.ScatterArchetypeMeshes.Length &&
                _pack.ScatterArchetypeMeshes[archetypeId] != null)
            {
                bool isFoliage = archetypeId >= 4;
                Material resolvedMat = _pack.PropIndirectMaterial;
                if (isFoliage)
                {
                    if (IsUrpCompatibleMaterial(_pack.FoliageAlphaMaterial)) resolvedMat = _pack.FoliageAlphaMaterial;
                    else if (IsUrpCompatibleMaterial(_pack.FoliageIndirectMaterial)) resolvedMat = _pack.FoliageIndirectMaterial;
                }
                if (IsUrpCompatibleMaterial(resolvedMat))
                {
                    mesh = _pack.ScatterArchetypeMeshes[archetypeId];
                    material = resolvedMat;
                    return true;
                }
            }
            mesh = _pack?.Whitebox?.WhiteboxDebrisMesh;
            material = _pack?.Whitebox?.WhiteboxTrimMaterial;
            return false;
        }

        /// <summary>按 AuxMeta 草海/芦苇下标 (0..1) 解析间接合批网格与材质（缺省回退 FoliageAlpha/FoliageIndirect）。</summary>
        public bool TryResolveGrassArchetype(int archetypeId, out Mesh mesh, out Material material)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null &&
                _pack.GrassArchetypeMeshes != null &&
                archetypeId >= 0 && archetypeId < _pack.GrassArchetypeMeshes.Length &&
                _pack.GrassArchetypeMeshes[archetypeId] != null)
            {
                Material resolvedMat = _pack.GrassSeaMaterial;
                if (!IsUrpCompatibleMaterial(resolvedMat)) resolvedMat = _pack.FoliageAlphaMaterial;
                if (!IsUrpCompatibleMaterial(resolvedMat)) resolvedMat = _pack.FoliageIndirectMaterial;
                if (IsUrpCompatibleMaterial(resolvedMat))
                {
                    mesh = _pack.GrassArchetypeMeshes[archetypeId];
                    material = resolvedMat;
                    return true;
                }
            }
            mesh = null;
            material = null;
            return false;
        }

        /// <summary>按 AuxMeta 线性战地套件下标 (0..3) 解析间接合批网格与材质（缺省回退 PropIndirectMaterial）。</summary>
        public bool TryResolveLinearArchetype(int archetypeId, out Mesh mesh, out Material material)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null &&
                _pack.LinearArchetypeMeshes != null &&
                archetypeId >= 0 && archetypeId < _pack.LinearArchetypeMeshes.Length &&
                _pack.LinearArchetypeMeshes[archetypeId] != null)
            {
                Material resolvedMat = IsUrpCompatibleMaterial(_pack.LinearPropMaterial)
                    ? _pack.LinearPropMaterial
                    : _pack.PropIndirectMaterial;
                if (IsUrpCompatibleMaterial(resolvedMat))
                {
                    mesh = _pack.LinearArchetypeMeshes[archetypeId];
                    material = resolvedMat;
                    return true;
                }
            }
            mesh = null;
            material = null;
            return false;
        }

        /// <summary>按废墟印章变体下标解析静态合批网格、材质与本地碰撞圆数组。</summary>
        public bool TryResolveRuinStampArchetype(int variantIndex, out Mesh mesh, out Material material, out Vector3[] localColliderCircles)
        {
            localColliderCircles = null;
            if (Mode != TerrainVisualMode.Whitebox && _pack != null)
            {
                if (_pack.Landmarks != null && _pack.Landmarks.Entries != null &&
                    variantIndex >= 0 && variantIndex < _pack.Landmarks.Entries.Length)
                {
                    LandmarkCatalogEntry entry = _pack.Landmarks.Entries[variantIndex];
                    localColliderCircles = entry.LocalColliderCircles;
                    if (entry.StaticBatchMesh != null && IsUrpCompatibleMaterial(entry.StaticBatchMaterial))
                    {
                        mesh = entry.StaticBatchMesh;
                        material = entry.StaticBatchMaterial;
                        return true;
                    }
                }
                if (_pack.RuinStampMeshes != null &&
                    variantIndex >= 0 && variantIndex < _pack.RuinStampMeshes.Length &&
                    _pack.RuinStampMeshes[variantIndex] != null &&
                    IsUrpCompatibleMaterial(_pack.RuinStampMaterial))
                {
                    mesh = _pack.RuinStampMeshes[variantIndex];
                    material = _pack.RuinStampMaterial;
                    return true;
                }
            }
            mesh = _pack?.Whitebox?.WhiteboxBlockMesh;
            material = _pack?.Whitebox?.WhiteboxTrimMaterial;
            return false;
        }

        /// <summary>按桶 26..33 英雄下标 (0..7) 解析直连网格与材质（缺失时安全返回 false 降级跳过）。</summary>
        public bool TryResolveHeroArchetype(int heroIndex, out Mesh mesh, out Material material)
        {
            mesh = null;
            material = null;
            if (Mode == TerrainVisualMode.Whitebox || _pack == null) return false;

            switch (heroIndex)
            {
                case 0: // StoneArchBridge (26)
                    mesh = _pack.StoneArchBridgeMesh;
                    material = _pack.RuinStampMaterial;
                    break;
                case 1: // EarthRiverBank (27)
                    mesh = _pack.EarthRiverBankMesh;
                    material = _pack.CliffTrimMaterial;
                    break;
                case 2: // UrbanViaductSpan (28)
                    mesh = _pack.UrbanViaductSpanMesh;
                    material = _pack.RuinStampMaterial;
                    break;
                case 3: // UrbanGantryCrane (29)
                    mesh = _pack.UrbanGantryCraneMesh;
                    material = _pack.RuinStampMaterial;
                    break;
                case 4: // UrbanPipeBridge (30)
                    mesh = _pack.UrbanPipeBridgeMesh;
                    material = _pack.RuinStampMaterial;
                    break;
                case 5: // UrbanOvergrowthA (31)
                    mesh = _pack.UrbanOvergrowthAMesh;
                    material = IsUrpCompatibleMaterial(_pack.FoliageAlphaMaterial)
                        ? _pack.FoliageAlphaMaterial
                        : _pack.FoliageIndirectMaterial;
                    break;
                case 6: // UrbanOvergrowthB (32)
                    mesh = _pack.UrbanOvergrowthBMesh;
                    material = IsUrpCompatibleMaterial(_pack.FoliageAlphaMaterial)
                        ? _pack.FoliageAlphaMaterial
                        : _pack.FoliageIndirectMaterial;
                    break;
                case 7: // RiverBoulder (33)
                    mesh = _pack.RiverBoulderMesh;
                    material = _pack.CliffTrimMaterial;
                    break;
            }

            return mesh != null && IsUrpCompatibleMaterial(material);
        }

        /// <summary>解析 4x2 贴地印花图集间接合批网格与材质。</summary>
        public bool TryResolveDecalAtlas(out Mesh quadMesh, out Material material)
        {
            if (Mode != TerrainVisualMode.Whitebox && _pack != null && IsUrpCompatibleMaterial(_pack.DecalAtlasMaterial))
            {
                quadMesh = _pack.DecalQuadMesh;
                material = _pack.DecalAtlasMaterial;
                return true;
            }
            quadMesh = _pack?.DecalQuadMesh;
            material = _pack?.Whitebox?.WhiteboxDecalMaterial;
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
