using System;
using System.Collections.Generic;
using System.IO;
using BinGames.TerrainVisual.GenV6;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace BinGames.Editor.TerrainVisual
{
    /// <summary>
    /// 地球 GenV6 正式星球美术总包（PlanetArtPack）一键装配与烘焙器。
    /// 从 Assets/GameRes/Raw/Terrain/Planets/earth/ 的 63 个正式源资产生成：
    /// - 16 层 1K sRGB/Linear BC7 Texture2DArray（VRAM <= 42.6 MB < 48 MB）
    /// - 256x16 Point BiomeTerrainLut（raw byte 0..15 双层主/副切片混合）
    /// - 6 个 URP Forward+ 材质（enableInstancing=true，0 品红）
    /// - 3x3 细分贴地印花 Quad 网格与 Ruin 本地碰撞圆
    /// - planet_earth_artpack.asset
    /// </summary>
    public static class TerrainEarthArtPackBuilder
    {
        public const string EarthRoot = "Assets/GameRes/Raw/Terrain/Planets/earth";
        public const string SlicesSourceDir = "Assets/GameRes/Art/Production~/terrain-v6-build/earth-slices";
        public const string DetailSlicesSourceDir = "Assets/GameRes/Art/Production~/terrain-v6-build/earth-detail-slices";
        public const string MacroGeoSourcePath = "Assets/GameRes/Art/Production~/terrain-v6-build/earth-macro/ter_earth_macro_geo.png";
        public const string MacroGeoAssetPath = EarthRoot + "/ter_earth_macro_geo.png";
        public const string CatalogJsonPath = "Assets/GameRes/Art/Production~/terrain-v6-build/terrain_catalog.json";
        public const string ArtPackPath = EarthRoot + "/planet_earth_artpack.asset";
        public const string GroundShader = "BinGames/Terrain/PlanetGroundV6";
        public const string WaterShader = "BinGames/Terrain/PlanetWaterV6";
        public const string PropShader = "BinGames/Terrain/PlanetPropIndirectV6";
        public const string FoliageShader = "BinGames/Terrain/PlanetFoliageV6";
        public const string GrassShader = "BinGames/Terrain/PlanetGrassV6";
        public const string DecalShader = "BinGames/Terrain/PlanetDecalV6";

        [Serializable]
        private sealed class CatalogColliderCircle
        {
            public float dx;
            public float dz;
            public float radius;
        }

        [Serializable]
        private sealed class CatalogGeometry
        {
            public CatalogColliderCircle[] collider_circles;
        }

        [Serializable]
        private sealed class CatalogItem
        {
            public string id;
            public string slot_group;
            public int archetype_index;
            public string fbx_path;
            public CatalogGeometry geometry;
        }

        [Serializable]
        private sealed class TerrainCatalogData
        {
            public int schema_version;
            public string planet_id;
            public CatalogItem[] items;
        }

        private static readonly string[] CliffFiles =
        {
            "env_earth_cliff_straight_4m_low.fbx",
            "env_earth_cliff_straight_4m_high.fbx",
            "env_earth_cliff_corner_out_4m.fbx",
            "env_earth_cliff_corner_in_4m.fbx",
            "env_earth_cliff_end_2m.fbx",
            "env_earth_cliff_t_4m.fbx",
            "env_earth_cliff_boulder_01.fbx",
        };

        private static readonly string[] RuinFiles =
        {
            "env_earth_ruin_corner_shell_a.fbx",
            "env_earth_ruin_warehouse_shell.fbx",
            "env_earth_ruin_yard_rubble.fbx",
            "env_earth_ruin_street_choke.fbx",
        };

        private static readonly string[] PropFiles =
        {
            "env_earth_prop_corrugated_sheet.fbx",
            "env_earth_prop_wood_frame.fbx",
            "env_earth_prop_rust_barrel_crate.fbx",
            "env_earth_prop_tilted_lamp.fbx",
            "env_earth_prop_dry_scrub_tuft.fbx",
            "env_earth_prop_jungle_vine_cluster.fbx",
            "env_earth_prop_jungle_shrub.fbx",
            "env_earth_prop_jungle_tree_ruin.fbx",
        };

        private static readonly string[] GrassFiles =
        {
            "env_earth_prop_grass_meadow_patch.fbx",
            "env_earth_prop_shore_reeds.fbx",
        };

        private static readonly string[] LinearFiles =
        {
            "env_earth_prop_road_barrier.fbx",
            "env_earth_prop_stone_wall.fbx",
            "env_earth_prop_sandbag_fence.fbx",
            "env_earth_prop_battle_wreck.fbx",
        };

        // 桶 26..33：金橄榄草原河谷 × 蔓生现代工业废墟城直连特色网格
        private const string StoneArchBridgePath = EarthRoot + "/Ruins/env_earth_arch_stone_bridge.fbx";
        private const string EarthRiverBankPath = EarthRoot + "/Cliffs/env_earth_arch_earth_bank.fbx";
        private const string UrbanViaductSpanPath = EarthRoot + "/Ruins/env_earth_urban_viaduct_span.fbx";
        private const string UrbanGantryCranePath = EarthRoot + "/Ruins/env_earth_urban_gantry_crane.fbx";
        private const string UrbanPipeBridgePath = EarthRoot + "/Ruins/env_earth_urban_pipe_bridge.fbx";
        private const string UrbanOvergrowthAPath = EarthRoot + "/Props/env_earth_urban_ruin_overgrowth_a.fbx";
        private const string UrbanOvergrowthBPath = EarthRoot + "/Props/env_earth_urban_ruin_overgrowth_b.fbx";
        private const string RiverBoulderPath = EarthRoot + "/Cliffs/env_earth_prop_river_boulder.fbx";

        [MenuItem("QA/Terrain/打包地球正式地形总包 (PlanetArtPack)", false, 312)]
        public static void BuildFromMenu()
        {
            bool ok = Build(out string summary);
            Debug.Log(summary);
            if (!ok) EditorUtility.DisplayDialog("打包失败", summary, "确定");
        }

        /// <summary>无头批处理入口：-executeMethod BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.BuildBatch</summary>
        public static void BuildBatch()
        {
            bool ok = Build(out string summary);
            Debug.Log(summary);
            if (!ok) EditorApplication.Exit(1);
        }

        public static bool Build(out string summary)
        {
            var log = new List<string>();
            if (!AssetDatabase.IsValidFolder(EarthRoot))
            {
                summary = $"[TerrainEarthArtPackBuilder] 缺少目录: {EarthRoot}";
                return false;
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            // 1. 批量规范化 TextureImporter / ModelImporter（保证 sRGB、NormalMap、0 碰撞体、可读用于烘阵列）
            ConfigureSourceImporters();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            // 2. 从 Production~/terrain-v6-build/earth-slices/ 烘焙 16 层 1K BC7 主地表阵列（~42.7 MB）
            Texture2DArray albedoArr = BuildSliceArray(SlicesSourceDir, "ter_earth_slice_", "albedo_h", 1024, 16, true, EarthRoot + "/ter_earth_albedo_arr.asset", out int builtA);
            Texture2DArray nrmArr = BuildSliceArray(SlicesSourceDir, "ter_earth_slice_", "nrm_sm_ao", 1024, 16, false, EarthRoot + "/ter_earth_nrm_arr.asset", out int builtN);
            if (albedoArr == null || nrmArr == null || builtA != 16 || builtN != 16)
            {
                summary = $"[TerrainEarthArtPackBuilder] 地表切片打包不足: albedo={builtA}, nrm={builtN}";
                return false;
            }

            // 2.5 烘焙 6 层 2K BC7 近景肉鸽微细节阵列（~64.0 MB，12 Mips，Trilinear，Aniso 8；缺失时安全降级）
            Texture2DArray detailAlbedoArr = null;
            Texture2DArray detailNrmArr = null;
            int builtDA = 0, builtDN = 0;
            if (Directory.Exists(DetailSlicesSourceDir))
            {
                detailAlbedoArr = BuildSliceArray(DetailSlicesSourceDir, "ter_earth_detail_", "albedo_h", 2048, 6, true, EarthRoot + "/ter_earth_detail_albedo_arr.asset", out builtDA);
                detailNrmArr = BuildSliceArray(DetailSlicesSourceDir, "ter_earth_detail_", "nrm_sm_ao", 2048, 6, false, EarthRoot + "/ter_earth_detail_nrm_arr.asset", out builtDN);
                if (builtDA != 6 || builtDN != 6)
                {
                    log.Add($"2K 近景微细节切片不完整: albedo={builtDA}/6, nrm={builtDN}/6");
                }
            }
            else
            {
                log.Add($"未找到 2K 近景微细节目录，保持降级: {DetailSlicesSourceDir}");
            }
            bool hasDetailArrays = detailAlbedoArr != null && detailNrmArr != null && builtDA == 6 && builtDN == 6;

            // 2.6 同步并配置 2K 高空 RTS 宏观大地貌图（~5.3 MB，Linear BC7，12 Mips，Trilinear，Aniso 8）
            Texture2D macroTex = SyncAndImportMacroGeoTexture(MacroGeoSourcePath, MacroGeoAssetPath, log);
            bool hasMacroGeo = macroTex != null;

            // 3. 烘焙 256x16 Point BiomeTerrainLut（raw byte 0..15 双层主/副切片混合）
            Texture2D lut = BuildEarthBiomeLut(EarthRoot + "/ter_earth_lut.asset");

            // 4. 创建/更新 7 个 URP 材质（含草/植被专用 PlanetFoliageV6，全部 enableInstancing=true）
            Material groundMat = CreateOrUpdateMat(EarthRoot + "/ter_earth_ground_mat.mat", GroundShader, mat =>
            {
                mat.SetTexture("_BiomeTerrainLut", lut);
                mat.SetTexture("_SplatAlbedoArray", albedoArr);
                mat.SetTexture("_SplatNormalArray", nrmArr);
                mat.SetFloat("_UseTextureArrays", 1.0f);
                mat.SetFloat("_UseLegacyDetailTex", 0.0f);
                mat.SetFloat("_WorldTileScale", 0.24f);
                mat.SetFloat("_HexScale", 0.42f);
                mat.SetFloat("_HexBlendSharpness", 2.8f);
                mat.SetFloat("_HeightBlendContrast", 0.10f);
                mat.SetFloat("_EdgeWarpAmplitude", 0.42f);
                mat.SetFloat("_MacroTileRatio", 0.27f);
                mat.SetFloat("_MacroToneStrength", 0.09f);
                mat.SetFloat("_ScreeSlopeStart", 0.15f);
                mat.SetFloat("_ScreeSlopePeak", 0.26f);
                mat.SetFloat("_LoessBankSliceIndex", 5.0f);
                mat.SetFloat("_LoessSlopeStart", 0.088f);
                mat.SetFloat("_LoessSlopeFull", 0.165f);
                mat.SetFloat("_LoessStrataScaleY", 2.15f);
                mat.SetFloat("_CliffNormalStrength", 1.45f);
                mat.SetFloat("_CliffSlopeThreshold", 0.28f);
                mat.SetFloat("_CliffSliceIndex", 6.0f);
                mat.SetFloat("_JungleCliffSliceIndex", 15.0f);
                mat.SetFloat("_RiverbedSliceIndex", 11.0f);
                mat.SetFloat("_PurifiedSliceIndex", 4.0f);
                mat.SetFloat("_CliffStrataScaleY", 1.55f);
                mat.SetColor("_CliffAlbedoColor", new Color(0.640f, 0.515f, 0.405f, 1.0f));
                mat.SetFloat("_MicroReliefAmplitude", 0.03f);
                mat.SetFloat("_WaterLevelY", -0.45f);
                // 粗砂颗粒、河滩水线外 2.0~3.0m 湿润浸润带与连续程序化路肩车辙参数（对齐 PlanetGroundV6）
                mat.SetFloat("_MicroGrainStrength", 1.05f);
                mat.SetFloat("_MicroGrainScale", 13.5f);
                mat.SetFloat("_BeachWetSwashWidth", 2.60f);
                mat.SetFloat("_RoadShoulderWidth", 0.42f);
                mat.SetFloat("_RoadRutStrength", 0.14f);
                // 方案 1：双镜头三档地表贴图与参数（对齐 PlanetGroundV6 定稿契约）
                if (detailAlbedoArr != null) mat.SetTexture("_DetailAlbedoArray", detailAlbedoArr);
                if (detailNrmArr != null) mat.SetTexture("_DetailNormalArray", detailNrmArr);
                mat.SetFloat("_UseDetailArray", hasDetailArrays ? 1.0f : 0.0f);
                mat.SetFloat("_DetailTileScale", 0.72f);
                mat.SetFloat("_DetailAlbedoStrength", 0.42f);
                mat.SetFloat("_DetailNormalStrength", 0.92f);
                mat.SetFloat("_DetailParallaxScale", 0.026f);
                mat.SetFloat("_DetailFootprintNear", 0.024f);
                mat.SetFloat("_DetailFootprintFar", 0.052f);
                if (macroTex != null) mat.SetTexture("_MacroGeoTex", macroTex);
                mat.SetFloat("_UseMacroGeo", hasMacroGeo ? 1.0f : 0.0f);
                mat.SetFloat("_MacroGeoScale", 0.0085f);
                mat.SetFloat("_MacroGeoStrength", 0.30f);
                mat.SetFloat("_MacroFootprintStart", 0.042f);
                mat.SetFloat("_MacroFootprintFull", 0.082f);
            });

            Material waterMat = CreateOrUpdateMat(EarthRoot + "/ter_earth_water_mat.mat", WaterShader, mat =>
            {
                mat.SetFloat("_EnableRefraction", 1.0f);
                mat.SetFloat("_RefractionStrength", 0.014f);
                mat.SetFloat("_WaterLevelY", -0.45f);
                mat.SetColor("_ShallowColor", new Color(0.40f, 0.54f, 0.60f, 0.34f));
                mat.SetColor("_DeepColor", new Color(0.12f, 0.24f, 0.34f, 0.86f));
                mat.SetFloat("_AbsorptionCoeff", 0.60f);
                mat.SetFloat("_ShoreTransparentDepth", 0.65f);
                mat.SetColor("_ShoreFoamColor", new Color(0.86f, 0.90f, 0.92f, 0.32f));
                mat.SetFloat("_ShoreFoamWidth", 0.22f);
                mat.SetFloat("_ShoreFoamStrength", 0.015f);
                mat.SetFloat("_SwashWaveSpeed", 1.25f);
                mat.SetFloat("_SwashFoamIntensity", 0.10f);
                mat.SetFloat("_WetBandWidth", 0.38f);
                mat.SetFloat("_WetBandDarken", 0.12f);
                mat.SetFloat("_WaveScale", 0.68f);
                mat.SetFloat("_WaveSpeed", 0.44f);
                mat.SetFloat("_WaveNormalStrength", 0.20f);
                mat.SetFloat("_WaveMicroScale", 3.25f);
                mat.SetFloat("_WaveMicroStrength", 0.26f);
                mat.SetFloat("_SpecRoughness", 0.034f);
                mat.SetFloat("_SpecIntensity", 1.45f);
            });

            Texture2D cliffAlb = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Cliffs/ter_earth_cliff_trim_albedo.png");
            Texture2D cliffNrm = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Cliffs/ter_earth_cliff_trim_nrm.png");
            Texture2D cliffMs = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Cliffs/ter_earth_cliff_trim_ms_ao.png");
            Material cliffMat = CreateOrUpdatePropMat(
                EarthRoot + "/ter_earth_cliff_trim_mat.mat", cliffAlb, cliffNrm, cliffMs,
                0.14f, 0.01f, false, 0.28f, 0.55f, 0.62f, 0.30f);
            if (cliffMat != null)
            {
                cliffMat.SetColor("_BaseColor", new Color(0.98f, 0.97f, 0.95f, 1.0f));
                cliffMat.SetFloat("_BumpScale", 1.15f);
                cliffMat.SetFloat("_RootOverlayHeight", 0.65f);
                cliffMat.SetFloat("_GroundPivotSinkScale", 0.28f);
                EditorUtility.SetDirty(cliffMat);
            }

            Texture2D ruinAlb = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Ruins/ter_earth_ruin_atlas_albedo.png");
            Texture2D ruinNrm = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Ruins/ter_earth_ruin_atlas_nrm.png");
            Texture2D ruinMs = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Ruins/ter_earth_ruin_atlas_ms_ao.png");
            Material ruinMat = CreateOrUpdatePropMat(
                EarthRoot + "/ter_earth_ruin_mat.mat", ruinAlb, ruinNrm, ruinMs,
                0.14f, 0.04f, false, 0.28f, 0.48f, 0.45f, 0.24f);
            if (ruinMat != null)
            {
                ruinMat.SetColor("_BaseColor", new Color(1.04f, 1.03f, 1.01f, 1.0f));
                ruinMat.SetFloat("_BumpScale", 1.15f);
                ruinMat.SetFloat("_RootOverlayHeight", 0.65f);
                ruinMat.SetColor("_DesertDustColor", new Color(0.54f, 0.50f, 0.44f, 1.0f));
                EditorUtility.SetDirty(ruinMat);
            }

            Texture2D propAlb = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_props_albedo.png");
            Texture2D propNrm = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_props_nrm.png");
            Texture2D propMs = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_props_ms_ao.png");
            Material propMat = CreateOrUpdatePropMat(
                EarthRoot + "/ter_earth_props_mat.mat", propAlb, propNrm, propMs,
                0.16f, 0.03f, false, 0.26f, 0.38f, 0.35f, 0.22f);

            Material foliageMat = CreateOrUpdateMat(EarthRoot + "/ter_earth_foliage_mat.mat", FoliageShader, mat =>
            {
                if (propAlb != null) mat.SetTexture("_BaseMap", propAlb);
                mat.SetColor("_BaseColor", new Color(0.98f, 1.0f, 0.94f, 1.0f));
                if (propNrm != null) mat.SetTexture("_BumpMap", propNrm);
                if (propMs != null) mat.SetTexture("_MetallicGlossMap", propMs);
                mat.SetFloat("_UseMetallicGlossMap", propMs != null ? 1.0f : 0.0f);
                mat.SetFloat("_Smoothness", 0.22f);
                mat.SetFloat("_Metallic", 0.0f);
                mat.SetFloat("_BumpScale", 0.85f);
                mat.SetFloat("_AlphaClip", 0.0f);
                mat.SetVector("_WindDirection", new Vector4(0.82f, 0.57f, 0.14f, 0.0f));
                mat.SetFloat("_WindSpeed", 1.45f);
                mat.SetFloat("_WindStrength", 0.14f);
                mat.SetFloat("_FlutterSpeed", 4.2f);
                mat.SetFloat("_FlutterStrength", 0.028f);
                mat.SetFloat("_WindAnchorHeight", 0.12f);
                mat.SetColor("_TranslucencyColor", new Color(0.64f, 0.78f, 0.24f, 1.0f));
                mat.SetFloat("_TranslucencyStrength", 0.58f);
                mat.SetFloat("_TranslucencyPower", 2.8f);
                mat.SetColor("_CanopyTipTint", new Color(1.10f, 1.12f, 0.96f, 1.0f));
                mat.SetFloat("_CanopyBaseShade", 0.78f);
                mat.SetFloat("_VariationStrength", 0.16f);
                mat.SetFloat("_GroundBlendHeight", 0.28f);
                mat.SetFloat("_GroundBlendStrength", 0.34f);
                mat.SetFloat("_WaterLevelY", -0.45f);
                mat.EnableKeyword("_TERRAIN_INDIRECT_BUFFER");
            });

            // 突袭4 + 轻吉卜力：加载 2K 镂空植被图集 & 2K 线性战地套件图集，创建 3 个专用材质
            Texture2D folAlb = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_foliage_atlas_albedo.png");
            Texture2D folNrm = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_foliage_atlas_nrm.png");
            Texture2D folMs = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_foliage_atlas_ms_ao.png");
            Material foliageAlphaMat = null;
            if (folAlb != null)
            {
                foliageAlphaMat = CreateOrUpdateMat(EarthRoot + "/ter_earth_foliage_alpha_mat.mat", FoliageShader, mat =>
                {
                    mat.SetTexture("_BaseMap", folAlb);
                    mat.SetColor("_BaseColor", new Color(0.98f, 1.0f, 0.95f, 1.0f));
                    if (folNrm != null) mat.SetTexture("_BumpMap", folNrm);
                    if (folMs != null) mat.SetTexture("_MetallicGlossMap", folMs);
                    mat.SetFloat("_UseMetallicGlossMap", folMs != null ? 1.0f : 0.0f);
                    mat.SetFloat("_Smoothness", 0.20f);
                    mat.SetFloat("_Metallic", 0.0f);
                    mat.SetFloat("_BumpScale", 0.80f);
                    mat.SetFloat("_AlphaClip", 1.0f);
                    mat.SetFloat("_AlphaCutoff", 0.36f);
                    mat.SetFloat("_Cull", 0.0f);
                    mat.SetFloat("_GrassDistanceFade", 0.0f);
                    mat.SetVector("_WindDirection", new Vector4(0.82f, 0.57f, 0.14f, 0.0f));
                    mat.SetFloat("_WindSpeed", 1.45f);
                    mat.SetFloat("_WindStrength", 0.14f);
                    mat.SetFloat("_FlutterSpeed", 4.2f);
                    mat.SetFloat("_FlutterStrength", 0.030f);
                    mat.SetFloat("_WindAnchorHeight", 0.16f);
                    mat.SetColor("_TranslucencyColor", new Color(0.68f, 0.80f, 0.28f, 1.0f));
                    mat.SetFloat("_TranslucencyStrength", 0.62f);
                    mat.SetFloat("_TranslucencyPower", 2.6f);
                    mat.SetColor("_CanopyTipTint", new Color(1.12f, 1.13f, 0.96f, 1.0f));
                    mat.SetFloat("_CanopyBaseShade", 0.82f);
                    mat.SetFloat("_VariationStrength", 0.16f);
                    mat.SetFloat("_GroundBlendHeight", 0.26f);
                    mat.SetFloat("_GroundBlendStrength", 0.30f);
                    mat.SetFloat("_WaterLevelY", -0.45f);
                    mat.EnableKeyword("_TERRAIN_INDIRECT_BUFFER");
                });
            }
            else
            {
                log.Add("未找到 env_earth_foliage_atlas_albedo.png，FoliageAlphaMaterial 暂保持 null");
            }

            // 写实摄影级细野草专属材质（PlanetGrassV6：强制朝上法线 + 0.55 Root AO + 85~125m 55°全景覆盖 + 克制 AlphaCutoff/MipBoost 防钝厚楔块）
            Material grassSeaMat = CreateOrUpdateMat(EarthRoot + "/ter_earth_grass_sea_mat.mat", GrassShader, mat =>
            {
                if (folAlb != null) mat.SetTexture("_BaseMap", folAlb);
                if (folNrm != null) mat.SetTexture("_BumpMap", folNrm);
                mat.SetFloat("_BumpScale", 0.22f);
                mat.SetFloat("_UseNormalMap", folNrm != null ? 1.0f : 0.0f);
                mat.SetFloat("_AlphaCutoff", 0.44f);
                mat.SetFloat("_MipAlphaBoost", 0.55f);
                mat.SetFloat("_UseIndirectBuffer", 1.0f);
                mat.SetFloat("_GrassFadeNear", 85.0f);
                mat.SetFloat("_GrassFadeFar", 125.0f);
                mat.SetFloat("_OrthoFadeNear", 28.0f);
                mat.SetFloat("_OrthoFadeFar", 52.0f);
                mat.SetColor("_TempRootColor", new Color(0.51f, 0.47f, 0.30f, 1.0f));
                mat.SetColor("_TempMidColor", new Color(0.60f, 0.56f, 0.34f, 1.0f));
                mat.SetColor("_TempTipColor", new Color(0.84f, 0.74f, 0.44f, 1.0f));
                mat.SetColor("_JungleRootColor", new Color(0.30f, 0.34f, 0.22f, 1.0f));
                mat.SetColor("_JungleTipColor", new Color(0.46f, 0.49f, 0.30f, 1.0f));
                mat.SetColor("_AridRootColor", new Color(0.54f, 0.48f, 0.33f, 1.0f));
                mat.SetColor("_AridTipColor", new Color(0.70f, 0.62f, 0.41f, 1.0f));
                mat.SetFloat("_RootGroundBlend", 0.92f);
                mat.SetFloat("_TextureTintWeight", 0.52f);
                mat.SetVector("_WindDirection", new Vector4(0.82f, 0.57f, 0.12f, 0.07f));
                mat.SetFloat("_WindSpeed", 1.40f);
                mat.SetFloat("_WindStrength", 0.16f);
                mat.SetFloat("_FlutterSpeed", 3.6f);
                mat.SetFloat("_FlutterStrength", 0.022f);
                mat.SetColor("_WindWaveCrestTint", new Color(1.08f, 1.05f, 0.96f, 1.0f));
                mat.SetFloat("_GhibliWrap", 0.62f);
                mat.SetColor("_ShadowTintColor", new Color(0.36f, 0.44f, 0.54f, 1.0f));
                mat.SetColor("_TranslucencyColor", new Color(0.95f, 0.86f, 0.56f, 1.0f));
                mat.SetFloat("_TranslucencyStrength", 0.56f);
                mat.SetFloat("_Smoothness", 0.08f);
                mat.SetFloat("_NormalUpBlend", 0.10f);
                mat.SetFloat("_WaterLevelY", -0.45f);
                mat.EnableKeyword("_TERRAIN_INDIRECT_BUFFER");
            });

            Texture2D linAlb = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_linear_atlas_albedo.png");
            Texture2D linNrm = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_linear_atlas_nrm.png");
            Texture2D linMs = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Props/env_earth_linear_atlas_ms_ao.png");
            Material linearMat = null;
            if (linAlb != null)
            {
                linearMat = CreateOrUpdatePropMat(
                    EarthRoot + "/ter_earth_linear_props_mat.mat", linAlb, linNrm, linMs,
                    0.16f, 0.08f, false, 0.30f, 0.38f, 0.42f, 0.24f);
            }
            else
            {
                log.Add("未找到 env_earth_linear_atlas_albedo.png，LinearPropMaterial 暂保持 null");
            }

            Texture2D decalAlb = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Decals/dcl_earth_atlas_albedo.png");
            Texture2D decalNrm = AssetDatabase.LoadAssetAtPath<Texture2D>(EarthRoot + "/Decals/dcl_earth_atlas_nrm.png");
            Material decalMat = CreateOrUpdateMat(EarthRoot + "/dcl_earth_atlas_mat.mat", DecalShader, mat =>
            {
                if (decalAlb != null) mat.SetTexture("_BaseMap", decalAlb);
                if (decalNrm != null) mat.SetTexture("_BumpMap", decalNrm);
                // 配合岩石深埋接地压暗泥土/AO 贴花与 4x2 图集，保持自然柔和透明度（既清晰接地又绝不黑焦炭）
                mat.SetColor("_BaseColor", new Color(1.04f, 1.02f, 0.99f, 0.32f));
                mat.SetFloat("_Smoothness", 0.08f);
                mat.SetFloat("_BumpScale", 0.45f);
                mat.SetFloat("_AtlasCols", 4.0f);
                mat.SetFloat("_AtlasRows", 2.0f);
                mat.SetFloat("_FlipAtlasRows", 0.0f);
                mat.SetFloat("_EdgeFeather", 0.18f);
                mat.SetFloat("_LongitudinalFeather", 0.24f);
                mat.SetFloat("_MicroReliefAmplitude", 0.03f);
                mat.SetFloat("_WaterLevelY", -0.45f);
                mat.SetFloat("_HeightBias", 0.028f);
                mat.EnableKeyword("_TERRAIN_INDIRECT_BUFFER");
            });

            // 5. 生成 3x3 细分贴地 Decal Quad
            Mesh decalQuad = BuildSubdividedDecalQuad(EarthRoot + "/dcl_earth_quad_mesh.asset");

            // 6. 优先读取 terrain_catalog.json 装配 FBX 列表与碰撞圆（按 archetype_index 严格排序，失败时兜底旧硬编码）
            TerrainCatalogData catalogData = TryLoadTerrainCatalog(CatalogJsonPath);
            string[] cliffPaths = ResolveAssetPaths(catalogData, "cliff_rock", EarthRoot + "/Cliffs/", CliffFiles);
            string[] ruinPaths = ResolveAssetPaths(catalogData, "ruin_stamp", EarthRoot + "/Ruins/", RuinFiles);
            string[] propPaths = ResolveAssetPaths(catalogData, "scatter_prop", EarthRoot + "/Props/", PropFiles);
            Mesh[] cliffMeshes = LoadFirstMeshesFromPaths(cliffPaths, log);
            Mesh[] ruinMeshes = LoadFirstMeshesFromPaths(ruinPaths, log);
            Mesh[] propMeshes = LoadFirstMeshesFromPaths(propPaths, log);
            string[] grassPaths = ResolveAssetPaths(catalogData, "grass_sea", EarthRoot + "/Props/", GrassFiles);
            string[] linearPaths = ResolveAssetPaths(catalogData, "linear_prop", EarthRoot + "/Props/", LinearFiles);
            Mesh[] grassMeshes = LoadFirstMeshesFromPaths(grassPaths, log);
            Mesh[] linearMeshes = LoadFirstMeshesFromPaths(linearPaths, log);

            // 6.5 载入桶 26..33 的 8 个草原河谷 × 蔓生工业城直连网格
            string[] heroPaths =
            {
                StoneArchBridgePath,
                EarthRiverBankPath,
                UrbanViaductSpanPath,
                UrbanGantryCranePath,
                UrbanPipeBridgePath,
                UrbanOvergrowthAPath,
                UrbanOvergrowthBPath,
                RiverBoulderPath,
            };
            Mesh[] heroMeshes = LoadFirstMeshesFromPaths(heroPaths, log);
            int heroOkCount = CountNonNull(heroMeshes);

            // 7. 读取废墟碰撞圆（优先 terrain_catalog.json，其次 env_earth_ruin_colliders.json，最后硬编码兜底）
            Dictionary<string, Vector3[]> ruinCircles = LoadRuinColliders(EarthRoot + "/Ruins/env_earth_ruin_colliders.json", catalogData);

            // 8. 装配 PlanetArtPack 与 LandmarkVisualCatalog
            var lmCatalog = LoadOrCreate<LandmarkVisualCatalog>(EarthRoot + "/ter_earth_landmarks.asset");
            lmCatalog.Entries = new LandmarkCatalogEntry[ruinMeshes.Length];
            for (int i = 0; i < ruinMeshes.Length; i++)
            {
                string key = Path.GetFileNameWithoutExtension(ruinPaths[i]);
                ruinCircles.TryGetValue(key, out Vector3[] circles);
                lmCatalog.Entries[i] = new LandmarkCatalogEntry
                {
                    SemanticTag = key,
                    BiomeId = 0,
                    FallbackWhiteboxKind = 1,
                    StaticBatchMesh = ruinMeshes[i],
                    StaticBatchMaterial = ruinMat,
                    LocalColliderCircles = circles ?? Array.Empty<Vector3>(),
                };
            }
            EditorUtility.SetDirty(lmCatalog);

            var pack = LoadOrCreate<PlanetArtPack>(ArtPackPath);
            pack.PlanetId = "earth";
            pack.GroundMaterialTemplate = groundMat;
            pack.WaterMaterialTemplate = waterMat;
            pack.AlbedoHeightArray = albedoArr;
            pack.NormalSmoothAoArray = nrmArr;
            pack.DetailAlbedoHeightArray = hasDetailArrays ? detailAlbedoArr : null;
            pack.DetailNormalSmoothAoArray = hasDetailArrays ? detailNrmArr : null;
            pack.MacroGeoTexture = macroTex;
            pack.BiomeTerrainLut = lut;
            pack.Atmosphere = new PlanetAtmosphereProfile
            {
                DayFogColor = new Color(0.76f, 0.79f, 0.82f, 1f),
                NightFogColor = new Color(0.08f, 0.11f, 0.16f, 1f),
                SunriseAngleDeg = 17.2f,
                NoonAngleDeg = 19.0f,
                SunsetAngleDeg = 17.0f,
                MinEmissionRatioAtNight = 0.92f,
            };
            pack.Lighting = new PlanetLightingPreset
            {
                SunDayColor = new Color(1.0f, 0.935f, 0.815f, 1.0f),
                SunDuskColor = new Color(1.0f, 0.86f, 0.70f, 1.0f),
                SunNightColor = new Color(0.52f, 0.64f, 0.88f, 1.0f),
                SunDayIntensity = 2.90f,
                SunNightIntensity = 0.36f,
                SunAzimuthStartDeg = 128f,
                SunAzimuthEndDeg = 148f,
                AmbientSkyColor = new Color(0.54f, 0.69f, 0.88f, 1.0f),
                AmbientEquatorColor = new Color(0.62f, 0.66f, 0.72f, 1.0f),
                AmbientGroundColor = new Color(0.34f, 0.36f, 0.38f, 1.0f),
                FogLinearStart = 125f,
                FogLinearEnd = 430f,
                AmbientDustAlpha = 0.08f,
            };
            pack.CliffTrimMaterial = cliffMat;
            pack.CliffTrimArchetypeMeshes = cliffMeshes;
            pack.RuinStampMaterial = ruinMat;
            pack.RuinStampMeshes = ruinMeshes;
            pack.PropIndirectMaterial = propMat;
            pack.FoliageIndirectMaterial = foliageMat;
            pack.FoliageAlphaMaterial = foliageAlphaMat;
            pack.GrassSeaMaterial = grassSeaMat;
            pack.LinearPropMaterial = linearMat;
            pack.ScatterArchetypeMeshes = propMeshes;
            pack.GrassArchetypeMeshes = grassMeshes;
            pack.LinearArchetypeMeshes = linearMeshes;
            pack.StoneArchBridgeMesh = heroMeshes[0];
            pack.EarthRiverBankMesh = heroMeshes[1];
            pack.UrbanViaductSpanMesh = heroMeshes[2];
            pack.UrbanGantryCraneMesh = heroMeshes[3];
            pack.UrbanPipeBridgeMesh = heroMeshes[4];
            pack.UrbanOvergrowthAMesh = heroMeshes[5];
            pack.UrbanOvergrowthBMesh = heroMeshes[6];
            pack.RiverBoulderMesh = heroMeshes[7];
            pack.DecalAtlasMaterial = decalMat;
            pack.DecalQuadMesh = decalQuad;
            pack.Landmarks = lmCatalog;
            EditorUtility.SetDirty(pack);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            summary = $"[TerrainEarthArtPackBuilder] PASS | slices={builtA}/{builtN} | detail={builtDA}/{builtDN} | macro={(hasMacroGeo ? "OK" : "MISSING")} | cliffs={CountNonNull(cliffMeshes)}/7 | ruins={CountNonNull(ruinMeshes)}/4 | props={CountNonNull(propMeshes)}/8 | grass={CountNonNull(grassMeshes)}/2 | linear={CountNonNull(linearMeshes)}/4 | hero={heroOkCount}/8 | artPack={ArtPackPath}" +
                      (log.Count > 0 ? "\nWarnings:\n - " + string.Join("\n - ", log) : string.Empty);
            return true;
        }

        private static void ConfigureSourceImporters()
        {
            string[] guids = AssetDatabase.FindAssets("t:Texture2D t:Model", new[] { EarthRoot });
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    var ti = AssetImporter.GetAtPath(path) as TextureImporter;
                    if (ti == null) continue;
                    bool isNormalMap = path.EndsWith("_nrm.png", StringComparison.OrdinalIgnoreCase);
                    bool isLinearData = path.EndsWith("_ms_ao.png", StringComparison.OrdinalIgnoreCase) ||
                                        path.EndsWith("_nrm_sm_ao.png", StringComparison.OrdinalIgnoreCase) ||
                                        path.EndsWith("_macro_geo.png", StringComparison.OrdinalIgnoreCase);
                    bool isDecalAlb = path.EndsWith("dcl_earth_atlas_albedo.png", StringComparison.OrdinalIgnoreCase);
                    bool isFoliageAlb = path.EndsWith("env_earth_foliage_atlas_albedo.png", StringComparison.OrdinalIgnoreCase);
                    bool isFoliageData = path.EndsWith("env_earth_foliage_atlas_nrm.png", StringComparison.OrdinalIgnoreCase) ||
                                         path.EndsWith("env_earth_foliage_atlas_ms_ao.png", StringComparison.OrdinalIgnoreCase);
                    bool isLinearDataMap = path.EndsWith("env_earth_linear_atlas_nrm.png", StringComparison.OrdinalIgnoreCase) ||
                                           path.EndsWith("env_earth_linear_atlas_ms_ao.png", StringComparison.OrdinalIgnoreCase);
                    bool isMacroGeo = path.EndsWith("_macro_geo.png", StringComparison.OrdinalIgnoreCase);

                    bool dirty = false;
                    if (isNormalMap)
                    {
                        if (ti.textureType != TextureImporterType.NormalMap)
                        {
                            ti.textureType = TextureImporterType.NormalMap;
                            dirty = true;
                        }
                    }
                    else if (ti.textureType != TextureImporterType.Default)
                    {
                        // 强制非 NormalMap 地形贴图脱离 Sprite(type=8)，避免禁用 Mipmap 与 Trilinear
                        ti.textureType = TextureImporterType.Default;
                        dirty = true;
                    }
                    bool wantSrgb = !isNormalMap && !isLinearData;
                    if (ti.sRGBTexture != wantSrgb) { ti.sRGBTexture = wantSrgb; dirty = true; }
                    int targetMaxSize = (isFoliageData || isLinearDataMap) ? 1024 : 2048;
                    if (ti.maxTextureSize != targetMaxSize && (isFoliageData || isLinearDataMap || ti.maxTextureSize < 2048))
                    {
                        ti.maxTextureSize = targetMaxSize;
                        dirty = true;
                    }
                    bool wantAlphaTrans = isDecalAlb || isFoliageAlb;
                    if (ti.alphaIsTransparency != wantAlphaTrans) { ti.alphaIsTransparency = wantAlphaTrans; dirty = true; }
                    if (!isNormalMap)
                    {
                        if (!ti.mipmapEnabled) { ti.mipmapEnabled = true; dirty = true; }
                        if (ti.filterMode != FilterMode.Trilinear) { ti.filterMode = FilterMode.Trilinear; dirty = true; }
                        if (ti.anisoLevel != 8) { ti.anisoLevel = 8; dirty = true; }
                    }
                    if (isMacroGeo)
                    {
                        if (ti.wrapMode != TextureWrapMode.Repeat) { ti.wrapMode = TextureWrapMode.Repeat; dirty = true; }
                        if (ti.textureCompression != TextureImporterCompression.Compressed) { ti.textureCompression = TextureImporterCompression.Compressed; dirty = true; }
                    }
                    if (dirty) ti.SaveAndReimport();
                }
                else if (path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
                {
                    var mi = AssetImporter.GetAtPath(path) as ModelImporter;
                    if (mi == null) continue;
                    bool dirty = false;
                    if (mi.addCollider) { mi.addCollider = false; dirty = true; }
                    if (mi.importAnimation) { mi.importAnimation = false; dirty = true; }
                    if (mi.importNormals != ModelImporterNormals.Import) { mi.importNormals = ModelImporterNormals.Import; dirty = true; }
                    if (mi.materialImportMode != ModelImporterMaterialImportMode.None)
                    {
                        mi.materialImportMode = ModelImporterMaterialImportMode.None;
                        dirty = true;
                    }
                    if (dirty) mi.SaveAndReimport();
                }
            }
        }

        private static Texture2D SyncAndImportMacroGeoTexture(string srcPath, string dstAssetPath, List<string> log)
        {
            if (!File.Exists(srcPath))
            {
                log.Add($"未找到 2K 宏观地貌源图，保持降级: {srcPath}");
                return AssetDatabase.LoadAssetAtPath<Texture2D>(dstAssetPath);
            }

            byte[] srcBytes = File.ReadAllBytes(srcPath);
            bool needWrite = !File.Exists(dstAssetPath);
            if (!needWrite)
            {
                byte[] dstBytes = File.ReadAllBytes(dstAssetPath);
                if (dstBytes.Length != srcBytes.Length) needWrite = true;
                else
                {
                    for (int i = 0; i < srcBytes.Length; i++)
                    {
                        if (srcBytes[i] != dstBytes[i]) { needWrite = true; break; }
                    }
                }
            }
            if (needWrite)
            {
                // 原地覆写目标 PNG，100% 保护 Unity .meta GUID
                File.WriteAllBytes(dstAssetPath, srcBytes);
                AssetDatabase.ImportAsset(dstAssetPath, ImportAssetOptions.ForceSynchronousImport);
            }

            var ti = AssetImporter.GetAtPath(dstAssetPath) as TextureImporter;
            if (ti != null)
            {
                bool dirty = false;
                if (ti.sRGBTexture) { ti.sRGBTexture = false; dirty = true; }
                if (ti.maxTextureSize != 2048) { ti.maxTextureSize = 2048; dirty = true; }
                if (!ti.mipmapEnabled) { ti.mipmapEnabled = true; dirty = true; }
                if (ti.filterMode != FilterMode.Trilinear) { ti.filterMode = FilterMode.Trilinear; dirty = true; }
                if (ti.anisoLevel != 8) { ti.anisoLevel = 8; dirty = true; }
                if (ti.wrapMode != TextureWrapMode.Repeat) { ti.wrapMode = TextureWrapMode.Repeat; dirty = true; }
                if (ti.alphaIsTransparency) { ti.alphaIsTransparency = false; dirty = true; }
                if (ti.textureCompression != TextureImporterCompression.Compressed) { ti.textureCompression = TextureImporterCompression.Compressed; dirty = true; }

                var st = ti.GetPlatformTextureSettings("Standalone");
                if (!st.overridden || st.maxTextureSize != 2048 || st.format != TextureImporterFormat.BC7)
                {
                    st.overridden = true;
                    st.maxTextureSize = 2048;
                    st.format = TextureImporterFormat.BC7;
                    st.textureCompression = TextureImporterCompression.Compressed;
                    ti.SetPlatformTextureSettings(st);
                    dirty = true;
                }
                if (dirty) ti.SaveAndReimport();
            }

            Texture2D tex = AssetDatabase.LoadAssetAtPath<Texture2D>(dstAssetPath);
            if (tex != null)
            {
                Debug.Log($"[TerrainEarthArtPackBuilder] MacroGeo synced: {dstAssetPath} | {tex.width}x{tex.height} | mips={tex.mipmapCount} | aniso={tex.anisoLevel} | filter={tex.filterMode}");
            }
            return tex;
        }

        private static Texture2DArray BuildSliceArray(string folder, string filePrefix, string suffix, int size, int count, bool srgb, string outPath, out int built)
        {
            built = 0;

            GraphicsFormat arrFmt = srgb ? GraphicsFormat.RGBA_BC7_SRGB : GraphicsFormat.RGBA_BC7_UNorm;
            var arr = new Texture2DArray(size, size, count, arrFmt, TextureCreationFlags.MipChain)
            {
                name = Path.GetFileNameWithoutExtension(outPath),
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 8,
            };

            int mipCount = arr.mipmapCount;
            bool linearRead = !srgb;
            for (int i = 0; i < count; i++)
            {
                string filePath = Path.Combine(folder, $"{filePrefix}{i:D2}_{suffix}.png");
                if (!File.Exists(filePath)) continue;

                byte[] pngBytes = File.ReadAllBytes(filePath);
                var tmp = new Texture2D(2, 2, TextureFormat.RGBA32, true, linearRead);
                try
                {
                    if (!tmp.LoadImage(pngBytes, false)) continue;
                    tmp.Apply(true, false);
                    EditorUtility.CompressTexture(tmp, TextureFormat.BC7, TextureCompressionQuality.Normal);
                    byte[] mipBytes = tmp.GetRawTextureData<byte>().ToArray();
                    for (int m = 0; m < mipCount; m++)
                    {
                        // 按 BC7 4x4 块 (16B/block) 精确计算本 mip 偏移，支持跨平台无 GPU Readback 持久化到 .asset
                        int offset = 0;
                        for (int pm = 0; pm < m; pm++)
                        {
                            int pw = Mathf.Max(1, size >> pm);
                            int ph = Mathf.Max(1, size >> pm);
                            offset += ((pw + 3) / 4) * ((ph + 3) / 4) * 16;
                        }
                        int mw = Mathf.Max(1, size >> m);
                        int mh = Mathf.Max(1, size >> m);
                        int mBytes = ((mw + 3) / 4) * ((mh + 3) / 4) * 16;
                        if (offset + mBytes <= mipBytes.Length)
                        {
                            var sliceMip = new byte[mBytes];
                            Buffer.BlockCopy(mipBytes, offset, sliceMip, 0, mBytes);
                            arr.SetPixelData(sliceMip, m, i);
                        }
                    }
                    built++;
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(tmp);
                }
            }
            arr.Apply(false, false);

            // 优先原地覆写现有 Texture2DArray 像素以保留 Unity .meta GUID；仅格式/尺寸/层数变化时重建
            Texture2DArray existingArr = AssetDatabase.LoadAssetAtPath<Texture2DArray>(outPath);
            Texture2DArray finalArr;
            if (existingArr != null &&
                existingArr.width == size &&
                existingArr.height == size &&
                existingArr.depth == count &&
                existingArr.graphicsFormat == arrFmt &&
                existingArr.mipmapCount == mipCount)
            {
                EditorUtility.CopySerialized(arr, existingArr);
                UnityEngine.Object.DestroyImmediate(arr);
                EditorUtility.SetDirty(existingArr);
                AssetDatabase.SaveAssetIfDirty(existingArr);
                finalArr = existingArr;
            }
            else
            {
                if (existingArr != null)
                {
                    Debug.LogWarning($"[TerrainEarthArtPackBuilder] 切片阵列规格变化，执行重建: {outPath}");
                    AssetDatabase.DeleteAsset(outPath);
                }
                AssetDatabase.CreateAsset(arr, outPath);
                AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceUpdate);
                finalArr = AssetDatabase.LoadAssetAtPath<Texture2DArray>(outPath);
            }
            long diskBytes = File.Exists(outPath) ? new FileInfo(outPath).Length : 0;
            Debug.Log($"[TerrainEarthArtPackBuilder] BC7 Array saved: {outPath} | {size}x{size}x{count} | fmt={finalArr.graphicsFormat} | mips={mipCount} | built={built} | fileMB={diskBytes / (1024.0 * 1024.0):F2}");
            return finalArr;
        }

        private static Texture2D BuildEarthBiomeLut(string outPath)
        {
            // R=primarySlice(0..15 raw byte), G=secondarySlice(0..15 raw byte), B=secondaryBlend(0..255), A=255
            var tex = new Texture2D(256, 16, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.None)
            {
                name = Path.GetFileNameWithoutExtension(outPath),
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            var px = new Color32[256 * 16];
            for (int b = 0; b < 16; b++)
            {
                for (int c = 0; c < 256; c++)
                {
                    byte p = 0, s = 0, w = 0;
                    switch (c)
                    {
                        case 0: // buildable
                            if (b == 8) { p = 12; s = 13; w = 135; }       // 丛林腐殖土 + 低饱和苔草
                            else if (b == 9) { p = 14; s = 13; w = 60; }   // 温带广袤大草原：阳光草甸 + 微量深绿苔草层次
                            else if (b == 3) { p = 11; s = 13; w = 85; }   // 沉淀湖潮湿泥草
                            else if (b == 1) { p = 3; s = 1; w = 75; }     // 破碎都市水泥碎沙
                            else { p = 0; s = 1; w = 96; }                 // 荒漠/归还谷地：干裂黄褐土 + 风积沙纹
                            break;
                        case 1: p = 11; s = 11; w = 0; break;              // water
                        case 2: p = 10; s = 7; w = 60; break;              // oil
                        case 3: p = 8; s = 5; w = 80; break;               // ore_metal
                        case 4: p = 9; s = 5; w = 80; break;               // ore_rare
                        case 5:                                            // ruin
                            if (b == 8) { p = 3; s = 13; w = 125; }        // 丛林废墟地基长满苔草
                            else { p = 3; s = 1; w = 95; }                 // 荒漠废墟积沙水泥板
                            break;
                        case 6: p = (byte)(b == 8 || b == 3 || b == 9 ? 15 : 6); s = 5; w = 70; break; // cliff
                        case 7: p = 7; s = 0; w = 60; break;               // scorched
                        case 8: p = 7; s = 9; w = 80; break;               // glazed
                        case 9: p = 11; s = 15; w = 90; break;             // frozen
                        case 10: p = 7; s = 10; w = 120; break;            // meltpit
                        case 11: p = 11; s = 11; w = 0; break;             // deep_water
                        case 12: p = 1; s = 11; w = 65; break;             // coast
                        case 13: p = 12; s = 11; w = 110; break;           // acid_marsh
                        case 14: p = (byte)(b == 8 ? 15 : 5); s = (byte)(b == 9 ? 5 : 6); w = 110; break; // low_cliff(草原用切片5分层黄土断坎)
                        case 15: p = 2; s = 1; w = 75; break;              // ramp
                        case 16:                                           // road
                            if (b == 8) { p = 2; s = 12; w = 70; }
                            else { p = 2; s = 1; w = 65; }
                            break;
                        case 17: p = 3; s = 6; w = 90; break;              // cover_wall
                        case 18: p = 15; s = 11; w = 80; break;            // ice_bridge
                        default: p = 0; s = 1; w = 64; break;
                    }
                    px[b * 256 + c] = new Color32(p, s, w, 255);
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, false);

            Texture2D existing = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
            if (existing != null)
            {
                EditorUtility.CopySerialized(tex, existing);
                UnityEngine.Object.DestroyImmediate(tex);
                EditorUtility.SetDirty(existing);
                return existing;
            }
            AssetDatabase.CreateAsset(tex, outPath);
            return tex;
        }

        private static Material CreateOrUpdatePropMat(
            string path, Texture2D alb, Texture2D nrm, Texture2D msAo,
            float smoothness, float metallic, bool alphaClip, float biomeOverlay,
            float groundBlendHeight, float groundBlendStrength, float groundContactAo)
        {
            return CreateOrUpdateMat(path, PropShader, mat =>
            {
                mat.SetFloat("_UseProceduralFallback", alb != null ? 0.0f : 1.0f);
                if (alb != null) mat.SetTexture("_BaseMap", alb);
                mat.SetColor("_BaseColor", new Color(0.95f, 0.93f, 0.90f, 1.0f));
                if (nrm != null) mat.SetTexture("_BumpMap", nrm);
                if (msAo != null) mat.SetTexture("_MetallicGlossMap", msAo);
                mat.SetFloat("_UseMetallicGlossMap", msAo != null ? 1.0f : 0.0f);
                mat.SetFloat("_Smoothness", smoothness);
                mat.SetFloat("_Metallic", metallic);
                mat.SetFloat("_AlphaClip", alphaClip ? 1.0f : 0.0f);
                mat.SetFloat("_BiomeOverlayStrength", biomeOverlay);
                mat.SetColor("_DesertDustColor", new Color(0.62f, 0.54f, 0.42f, 1.0f));
                mat.SetColor("_TemperateMossColor", new Color(0.48f, 0.47f, 0.33f, 1.0f));
                mat.SetColor("_JungleMossColor", new Color(0.32f, 0.40f, 0.25f, 1.0f));
                mat.SetFloat("_GroundBlendHeight", groundBlendHeight);
                mat.SetFloat("_GroundBlendStrength", groundBlendStrength);
                mat.SetFloat("_GroundContactAO", groundContactAo);
                mat.SetFloat("_GroundPivotSinkScale", 0.0f);
                mat.SetFloat("_WaterLevelY", -0.45f);
                mat.EnableKeyword("_TERRAIN_INDIRECT_BUFFER");
            });
        }

        private static Material CreateOrUpdateMat(string path, string shaderName, Action<Material> configure)
        {
            Shader s = Shader.Find(shaderName);
            if (s == null) throw new InvalidOperationException($"找不到 Shader: {shaderName}");

            Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(s) { name = Path.GetFileNameWithoutExtension(path), enableInstancing = true };
                configure?.Invoke(mat);
                AssetDatabase.CreateAsset(mat, path);
            }
            else
            {
                mat.shader = s;
                mat.enableInstancing = true;
                configure?.Invoke(mat);
                EditorUtility.SetDirty(mat);
            }
            return mat;
        }

        private static Mesh BuildSubdividedDecalQuad(string outPath)
        {
            const int Sub = 3;
            int vDim = Sub + 1;
            var verts = new Vector3[vDim * vDim];
            var uvs = new Vector2[vDim * vDim];
            var norms = new Vector3[vDim * vDim];
            var tans = new Vector4[vDim * vDim];
            var tris = new int[Sub * Sub * 6];
            for (int y = 0; y < vDim; y++)
            {
                for (int x = 0; x < vDim; x++)
                {
                    int i = y * vDim + x;
                    float u = x / (float)Sub;
                    float v = y / (float)Sub;
                    verts[i] = new Vector3(u - 0.5f, 0f, v - 0.5f);
                    uvs[i] = new Vector2(u, v);
                    norms[i] = Vector3.up;
                    tans[i] = new Vector4(1f, 0f, 0f, 1f);
                }
            }
            int w = 0;
            for (int y = 0; y < Sub; y++)
            {
                for (int x = 0; x < Sub; x++)
                {
                    int a = y * vDim + x;
                    tris[w++] = a; tris[w++] = a + vDim; tris[w++] = a + vDim + 1;
                    tris[w++] = a; tris[w++] = a + vDim + 1; tris[w++] = a + 1;
                }
            }
            var m = new Mesh { name = "dcl_earth_quad_mesh" };
            m.vertices = verts;
            m.uv = uvs;
            m.normals = norms;
            m.tangents = tans;
            m.triangles = tris;
            m.RecalculateBounds();

            Mesh existing = AssetDatabase.LoadAssetAtPath<Mesh>(outPath);
            if (existing != null)
            {
                EditorUtility.CopySerialized(m, existing);
                UnityEngine.Object.DestroyImmediate(m);
                EditorUtility.SetDirty(existing);
                return existing;
            }
            AssetDatabase.CreateAsset(m, outPath);
            return m;
        }

        private static TerrainCatalogData TryLoadTerrainCatalog(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string raw = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(raw)) return null;
                var data = JsonUtility.FromJson<TerrainCatalogData>(raw);
                if (data == null || data.items == null || data.items.Length == 0) return null;
                Debug.Log($"[TerrainEarthArtPackBuilder] 已加载 terrain_catalog.json（共 {data.items.Length} 项）");
                return data;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[TerrainEarthArtPackBuilder] 解析 terrain_catalog.json 失败，回退硬编码兜底: {ex.Message}");
                return null;
            }
        }

        private static string[] ResolveAssetPaths(TerrainCatalogData catalog, string slotGroup, string fallbackDir, string[] fallbackFiles)
        {
            if (catalog != null && catalog.items != null)
            {
                var matched = new List<CatalogItem>();
                foreach (var it in catalog.items)
                {
                    if (it != null && it.slot_group == slotGroup && !string.IsNullOrWhiteSpace(it.fbx_path))
                    {
                        matched.Add(it);
                    }
                }
                if (matched.Count > 0)
                {
                    matched.Sort((a, b) => a.archetype_index.CompareTo(b.archetype_index));
                    var res = new string[matched.Count];
                    for (int i = 0; i < matched.Count; i++)
                    {
                        string rel = matched[i].fbx_path.Replace('\\', '/').TrimStart('/');
                        res[i] = rel.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                            ? rel
                            : "Assets/GameRes/" + rel;
                    }
                    return res;
                }
            }
            var fb = new string[fallbackFiles.Length];
            for (int i = 0; i < fallbackFiles.Length; i++) fb[i] = fallbackDir + fallbackFiles[i];
            return fb;
        }

        private static Mesh[] LoadFirstMeshesFromPaths(string[] assetPaths, List<string> log)
        {
            var res = new Mesh[assetPaths.Length];
            for (int i = 0; i < assetPaths.Length; i++)
            {
                string path = assetPaths[i];
                UnityEngine.Object[] objs = AssetDatabase.LoadAllAssetsAtPath(path);
                Mesh found = null;
                foreach (UnityEngine.Object o in objs)
                {
                    if (o is Mesh m && !m.name.StartsWith("__preview__", StringComparison.OrdinalIgnoreCase))
                    {
                        found = m;
                        break;
                    }
                }
                if (found == null) log.Add($"未找到网格: {path}");
                res[i] = found;
            }
            return res;
        }

        private static Dictionary<string, Vector3[]> LoadRuinColliders(string assetPath, TerrainCatalogData catalog = null)
        {
            var dict = new Dictionary<string, Vector3[]>(StringComparer.Ordinal);
            // 1. 优先从 terrain_catalog.json 读取
            if (catalog != null && catalog.items != null)
            {
                foreach (var it in catalog.items)
                {
                    if (it == null || it.slot_group != "ruin_stamp" || string.IsNullOrWhiteSpace(it.id)) continue;
                    var list = it.geometry?.collider_circles;
                    if (list == null || list.Length == 0) continue;
                    var arr = new Vector3[list.Length];
                    for (int i = 0; i < list.Length; i++)
                    {
                        arr[i] = new Vector3(list[i].dx, list[i].dz, list[i].radius);
                    }
                    dict[it.id] = arr;
                }
                if (dict.Count > 0)
                {
                    Debug.Log($"[TerrainEarthArtPackBuilder] 已从 terrain_catalog.json 读取 {dict.Count} 组废墟碰撞圆");
                    return dict;
                }
            }
            // 2. 兜底硬编码（当 JSON 缺失或解析失败时保证旧流程不崩）
            Debug.LogWarning($"[TerrainEarthArtPackBuilder] 未从 catalog 读取到废墟碰撞圆，回退默认数值（参考 {assetPath}）");
            dict["env_earth_ruin_corner_shell_a"] = new[]
            {
                new Vector3(-1.75f, 2.05f, 2.25f),
                new Vector3(1.85f, 2.35f, 1.85f),
                new Vector3(-2.15f, -1.45f, 1.95f),
            };
            dict["env_earth_ruin_warehouse_shell"] = new[]
            {
                new Vector3(-2.15f, 0.15f, 2.85f),
                new Vector3(2.35f, 0.65f, 2.35f),
            };
            dict["env_earth_ruin_yard_rubble"] = new[]
            {
                new Vector3(0.0f, 0.0f, 2.45f),
            };
            dict["env_earth_ruin_street_choke"] = new[]
            {
                new Vector3(-1.45f, 0.25f, 1.55f),
                new Vector3(1.15f, -0.25f, 1.50f),
            };
            return dict;
        }

        private static T LoadOrCreate<T>(string path) where T : ScriptableObject
        {
            T existing = AssetDatabase.LoadAssetAtPath<T>(path);
            if (existing != null) return existing;
            T created = ScriptableObject.CreateInstance<T>();
            created.name = Path.GetFileNameWithoutExtension(path);
            AssetDatabase.CreateAsset(created, path);
            return created;
        }

        private static int CountNonNull(Mesh[] arr)
        {
            int n = 0;
            if (arr != null) foreach (var m in arr) if (m != null) n++;
            return n;
        }
    }
}
