// 首批 4 大标杆特效资源与预制体一键重建工具（MenuItem 符合 check-menu-layout.sh 白名单）。
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class VfxBenchmarkPrefabBuilder
    {
        public const string SixWayTexDir = "Assets/GameRes/Raw/Effects/Textures/SixWay";
        public const string BaseTexDir = "Assets/GameRes/Raw/Effects/Textures";
        public const string MeshDir = "Assets/GameRes/Raw/Effects/Meshes";
        public const string MatDir = "Assets/GameRes/Raw/Effects/Materials/Benchmark";
        public const string EffectsRoot = "Assets/GameRes/Raw/Effects";

        // 严格阵营与语义色标（03-阵营视觉语言.md / 08-提示词-特效与图标.md）
        private static readonly Color CyanPlayer = new Color(0.212f, 0.839f, 0.906f, 1f);        // #36D6E7 玩家专属
        private static readonly Color FoundryOrange = new Color(1.000f, 0.541f, 0.165f, 1f);     // #FF8A2A 铸造熔炉橙
        private static readonly Color AlertRed = new Color(0.898f, 0.282f, 0.302f, 1f);          // #E5484D 警报红
        private static readonly Color ElectricYellow = new Color(1.000f, 0.949f, 0.478f, 1f);    // #FFF27A 电击亮黄白（严禁青蓝）
        private static readonly Color FireCoolOrangeRed = new Color(1.000f, 0.353f, 0.122f, 1f); // #FF5A1F 燃烧橙红
        private static readonly Color ShadowSlate = new Color(0.169f, 0.204f, 0.259f, 1f);       // #2B3442 冷暗背光

        private static readonly List<ParticleSystemVertexStream> SixWayVertexStreams = new List<ParticleSystemVertexStream>
        {
            ParticleSystemVertexStream.Position,
            ParticleSystemVertexStream.Normal,
            ParticleSystemVertexStream.Color,
            ParticleSystemVertexStream.UV,
            ParticleSystemVertexStream.UV2,
            ParticleSystemVertexStream.AnimBlend,
            ParticleSystemVertexStream.AgePercent,
        };

        private sealed class MaterialBundle
        {
            public Material SmokeHeavy6Way;
            public Material SmokeTrail6Way;
            public Material DustLight6Way;
            public Material FireDeflagrate6Way;
            public Material SteamSolid6Way;
            public Material TracerCyan;
            public Material TracerFoundry;
            public Material WarningGround;
            public Material ArcYellow;
            public Material BeamCyan;
            public Material BeamFlareCyan;
            public Material MoltenSpot;
            public Material MuzzleFlashPhys;
            public Material DustShockwave;
            public Material OilSlick;
            public Material ShrapnelMetal;
            public Material SparkHot;
            public Material SparkCyan;
            public Material SparkElectric;
            public Material ShockRing;
            public Material SmokeRibbon;
        }

        private sealed class MeshBundle
        {
            public Mesh TracerBolt;
            public Mesh HeavyShell;
            public Mesh ShrapnelChunk;
            public Mesh ShockRing;
            public Mesh CuttingBeam;
            public Mesh HexDome;
        }

        [MenuItem("BinGames/功能美术/特效管线/重建首批标杆特效资源与预制体")]
        public static void BuildAllMenu()
        {
            BuildAll();
        }

        /// <summary>主编辑器与命令行批处理统一入口：配置贴图 → 生成/更新材质 → 重建 9 个正式标杆 Prefab。</summary>
        public static void BuildAll()
        {
            var missing = new List<string>();
            int texCount = ConfigureTextures(missing);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            EnsureFolder(MatDir);
            MaterialBundle mats = BuildMaterials(missing, out int matCount);
            MeshBundle meshes = LoadMeshes(missing);

            int prefabCount = BuildBenchmarkPrefabs(mats, meshes, missing);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            if (missing.Count > 0)
            {
                Debug.LogWarning(
                    $"[VfxBenchmarkPrefabBuilder] 完成（存在 {missing.Count} 项上游资源尚未就绪，已安全跳过/回退）：" +
                    $"贴图={texCount} 材质={matCount} 预制体={prefabCount}\n- " +
                    string.Join("\n- ", missing));
            }
            else
            {
                Debug.Log($"[VfxBenchmarkPrefabBuilder] 全部构建完成：贴图={texCount} 材质={matCount} 预制体={prefabCount}（零缺失）。");
            }
        }

        // ── Step 1: 批量配置 6-Way 与遮罩贴图导入参数 ──

        private static int ConfigureTextures(List<string> missing)
        {
            if (!Directory.Exists(SixWayTexDir))
            {
                missing.Add($"缺少目录：{SixWayTexDir}");
                return 0;
            }

            int updated = 0;
            string[] sixWayFiles = Directory.GetFiles(SixWayTexDir, "*_6way_*.png", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < sixWayFiles.Length; i++)
            {
                string assetPath = ToAssetPath(sixWayFiles[i]);
                if (ConfigureLinearTexture(assetPath, alphaIsTransparency: false, maxSize: 2048))
                {
                    updated++;
                }
            }

            // 无缝火焰湍流噪波（独立导入为 Repeat + Mipmap + Linear）
            string noisePath = $"{SixWayTexDir}/vfx_fire_turbulence_noise.png";
            if (!File.Exists(noisePath))
            {
                missing.Add($"缺少无缝噪波图：{noisePath}");
            }
            else if (ConfigureLinearTexture(noisePath, alphaIsTransparency: false, maxSize: 1024, wrapMode: TextureWrapMode.Repeat, mipmapEnabled: true))
            {
                updated++;
            }

            string[] maskNames =
            {
                "vfx_warning_ring_mask.png",
                "vfx_arc_bolt_mask.png",
                "vfx_oil_slick_mask.png",
                "vfx_tracer_core_mask.png",
                "vfx_beam_flare_mask.png",
                "vfx_muzzle_flash_mask.png",
                "vfx_molten_spot_mask.png",
            };
            for (int i = 0; i < maskNames.Length; i++)
            {
                string path = $"{SixWayTexDir}/{maskNames[i]}";
                if (!File.Exists(path))
                {
                    missing.Add($"缺少遮罩图：{path}");
                    continue;
                }
                if (ConfigureLinearTexture(path, alphaIsTransparency: true, maxSize: 1024, wrapMode: TextureWrapMode.Clamp, mipmapEnabled: false))
                {
                    updated++;
                }
            }

            return updated;
        }

        private static bool ConfigureLinearTexture(
            string assetPath,
            bool alphaIsTransparency,
            int maxSize,
            TextureWrapMode wrapMode = TextureWrapMode.Clamp,
            bool mipmapEnabled = false)
        {
            var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (importer == null)
            {
                return false;
            }

            // 先清除历史残留的多切片 Sprite 数据（避免 so.ApplyModifiedPropertiesWithoutUndo 覆盖后续 C# Importer 设置）
            var so = new SerializedObject(importer);
            bool soDirty = false;
            SerializedProperty spritesProp = so.FindProperty("m_SpriteSheet.m_Sprites");
            if (spritesProp != null && spritesProp.isArray && spritesProp.arraySize > 0)
            {
                spritesProp.ClearArray();
                soDirty = true;
            }
            SerializedProperty internalIdProp = so.FindProperty("m_InternalIDToNameTable");
            if (internalIdProp != null && internalIdProp.isArray && internalIdProp.arraySize > 0)
            {
                internalIdProp.ClearArray();
                soDirty = true;
            }
            SerializedProperty legacyIdProp = so.FindProperty("internalIDToNameTable");
            if (legacyIdProp != null && legacyIdProp.isArray && legacyIdProp.arraySize > 0)
            {
                legacyIdProp.ClearArray();
                soDirty = true;
            }
            if (soDirty)
            {
                so.ApplyModifiedPropertiesWithoutUndo();
            }

            bool dirty = soDirty;
            if (importer.textureType != TextureImporterType.Default) { importer.textureType = TextureImporterType.Default; dirty = true; }
            if (importer.spriteImportMode != SpriteImportMode.None) { importer.spriteImportMode = SpriteImportMode.None; dirty = true; }
            if (importer.sRGBTexture) { importer.sRGBTexture = false; dirty = true; }
            if (importer.mipmapEnabled != mipmapEnabled) { importer.mipmapEnabled = mipmapEnabled; dirty = true; }
            if (importer.wrapMode != wrapMode) { importer.wrapMode = wrapMode; dirty = true; }
            if (importer.filterMode != FilterMode.Bilinear) { importer.filterMode = FilterMode.Bilinear; dirty = true; }
            if (importer.alphaIsTransparency != alphaIsTransparency) { importer.alphaIsTransparency = alphaIsTransparency; dirty = true; }
            if (importer.maxTextureSize != maxSize) { importer.maxTextureSize = maxSize; dirty = true; }
            if (importer.textureCompression != TextureImporterCompression.CompressedHQ)
            {
                importer.textureCompression = TextureImporterCompression.CompressedHQ;
                dirty = true;
            }

            TextureImporterPlatformSettings pc = importer.GetPlatformTextureSettings("Standalone");
            if (!pc.overridden || pc.maxTextureSize != maxSize || pc.textureCompression != TextureImporterCompression.CompressedHQ)
            {
                pc.overridden = true;
                pc.maxTextureSize = maxSize;
                pc.textureCompression = TextureImporterCompression.CompressedHQ;
                importer.SetPlatformTextureSettings(pc);
                dirty = true;
            }

            if (dirty)
            {
                importer.SaveAndReimport();
            }
            return true;
        }

        // ── Step 2: 标准化材质 ──

        private static MaterialBundle BuildMaterials(List<string> missing, out int count)
        {
            count = 0;
            Shader sixWayShader = FindRequiredShader("BinGames/UrpSmokeSixWay", "Universal Render Pipeline/Particles/Unlit", missing);
            Shader tracerShader = FindRequiredShader("BinGames/UrpProjectileTracer", "Universal Render Pipeline/Particles/Unlit", missing);
            Shader warningShader = FindRequiredShader("BinGames/UrpWarningDecal", "Universal Render Pipeline/Particles/Unlit", missing);
            Shader arcBeamShader = FindRequiredShader("BinGames/UrpIndustrialArcBeam", "Universal Render Pipeline/Particles/Unlit", missing);
            Shader groundScarShader = Shader.Find("BinGames/UrpGroundScarLit");
            Shader urpLitShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            Shader urpParticleUnlit = Shader.Find("Universal Render Pipeline/Particles/Unlit") ?? urpLitShader;

            Texture2D texWarning = LoadTex($"{SixWayTexDir}/vfx_warning_ring_mask.png", missing);
            Texture2D texArc = LoadTex($"{SixWayTexDir}/vfx_arc_bolt_mask.png", missing);
            Texture2D texOil = LoadTex($"{SixWayTexDir}/vfx_oil_slick_mask.png", missing);
            Texture2D texTracer = LoadTex($"{SixWayTexDir}/vfx_tracer_core_mask.png", missing);
            Texture2D texFireNoise = LoadTex($"{SixWayTexDir}/vfx_fire_turbulence_noise.png", missing);
            Texture2D texBeamFlare = LoadTex($"{SixWayTexDir}/vfx_beam_flare_mask.png", missing);
            Texture2D texMuzzleFlash = LoadTex($"{SixWayTexDir}/vfx_muzzle_flash_mask.png", missing);
            Texture2D texMoltenSpot = LoadTex($"{SixWayTexDir}/vfx_molten_spot_mask.png", missing);
            Texture2D texSpark = LoadTex($"{BaseTexDir}/vfx_spark_streak.png", missing);
            Texture2D texGlow = LoadTex($"{BaseTexDir}/vfx_soft_glow.png", missing);
            Texture2D texRing = LoadTex($"{BaseTexDir}/vfx_ring_mask.png", missing);

            var bundle = new MaterialBundle();

            // 5 套 6-Way 体积烟火材质（V2：黑体辐射色带 + 湍流撕裂侵蚀 + 寿命物理降温，非火烟雾严格零火焰零烟灰压暗）
            Color v2FireCool = new Color(1.1f, 0.08f, 0.005f, 1f);
            Color v2FireMid = new Color(2.4f, 0.36f, 0.02f, 1f);
            Color v2FireHot = new Color(3.6f, 1.8f, 0.45f, 1f);

            bundle.SmokeHeavy6Way = CreateOrUpdateSixWayMat(
                "m_vfx_smoke_heavy_6way", sixWayShader, "fx_exp_smoke_heavy",
                smokeTint: new Color(0.56f, 0.54f, 0.52f, 1f), shadowTint: new Color(0.12f, 0.15f, 0.21f, 1f),
                sunBoost: 2.0f, ambientBoost: 0.42f, fireIntensity: 0.55f,
                fireColorCool: v2FireCool, fireColorMid: v2FireMid, fireColorHot: v2FireHot,
                fireNoiseTex: texFireNoise, fireNoiseScale: 2.8f, fireScrollSpeed: 0.55f,
                fireErosion: 0.72f, sootOcclusion: 0.65f, fireLifeCooling: 2.6f,
                softFade: 0.65f, alphaClip: 0.02f, castShadow: true, castShadowCutoff: 0.35f, missing);
            count++;

            bundle.SmokeTrail6Way = CreateOrUpdateSixWayMat(
                "m_vfx_smoke_trail_6way", sixWayShader, "fx_smoke_plume_trail",
                smokeTint: new Color(0.62f, 0.64f, 0.68f, 0.92f), shadowTint: new Color(0.18f, 0.22f, 0.28f, 1f),
                sunBoost: 1.70f, ambientBoost: 0.52f, fireIntensity: 0.0f,
                fireColorCool: v2FireCool, fireColorMid: v2FireMid, fireColorHot: v2FireHot,
                fireNoiseTex: texFireNoise, fireNoiseScale: 2.4f, fireScrollSpeed: 0.40f,
                fireErosion: 0.65f, sootOcclusion: 0.0f, fireLifeCooling: 1.8f,
                softFade: 0.55f, alphaClip: 0.01f, castShadow: false, castShadowCutoff: 0.35f, missing);
            count++;

            bundle.DustLight6Way = CreateOrUpdateSixWayMat(
                "m_vfx_dust_light_6way", sixWayShader, "fx_muzzle_dust_light",
                smokeTint: new Color(0.70f, 0.67f, 0.62f, 0.76f), shadowTint: new Color(0.24f, 0.26f, 0.30f, 1f),
                sunBoost: 1.45f, ambientBoost: 0.58f, fireIntensity: 0.0f,
                fireColorCool: v2FireCool, fireColorMid: v2FireMid, fireColorHot: v2FireHot,
                fireNoiseTex: texFireNoise, fireNoiseScale: 2.4f, fireScrollSpeed: 0.40f,
                fireErosion: 0.65f, sootOcclusion: 0.0f, fireLifeCooling: 1.8f,
                softFade: 0.45f, alphaClip: 0.01f, castShadow: false, castShadowCutoff: 0.45f, missing);
            count++;

            bundle.FireDeflagrate6Way = CreateOrUpdateSixWayMat(
                "m_vfx_fire_deflagrate_6way", sixWayShader, "fx_fire_deflagrate",
                smokeTint: new Color(0.24f, 0.19f, 0.17f, 1f), shadowTint: new Color(0.09f, 0.08f, 0.08f, 1f),
                sunBoost: 1.35f, ambientBoost: 0.34f, fireIntensity: 0.78f,
                fireColorCool: v2FireCool, fireColorMid: v2FireMid, fireColorHot: v2FireHot,
                fireNoiseTex: texFireNoise, fireNoiseScale: 3.0f, fireScrollSpeed: 0.65f,
                fireErosion: 0.75f, sootOcclusion: 0.62f, fireLifeCooling: 1.6f,
                softFade: 0.55f, alphaClip: 0.02f, castShadow: false, castShadowCutoff: 0.45f, missing);
            count++;

            bundle.SteamSolid6Way = CreateOrUpdateSixWayMat(
                "m_vfx_steam_solid_6way", sixWayShader, "fx_steam_solid",
                smokeTint: new Color(0.84f, 0.87f, 0.91f, 0.92f), shadowTint: new Color(0.32f, 0.38f, 0.48f, 1f),
                sunBoost: 1.65f, ambientBoost: 0.72f, fireIntensity: 0.0f,
                fireColorCool: v2FireCool, fireColorMid: v2FireMid, fireColorHot: v2FireHot,
                fireNoiseTex: texFireNoise, fireNoiseScale: 2.2f, fireScrollSpeed: 0.35f,
                fireErosion: 0.65f, sootOcclusion: 0.0f, fireLifeCooling: 1.8f,
                softFade: 0.60f, alphaClip: 0.01f, castShadow: false, castShadowCutoff: 0.40f, missing);
            count++;

            // 曳光弹（玩家青蓝 + 铸造熔炉橙，压稳 HDR 防过曝白化）
            bundle.TracerCyan = CreateOrUpdateTracerMat("m_vfx_tracer_cyan", tracerShader, texTracer,
                CyanPlayer, coreIntensity: 2.3f, tailSmokeTint: new Color(0.68f, 0.78f, 0.82f, 0.45f));
            count++;

            bundle.TracerFoundry = CreateOrUpdateTracerMat("m_vfx_tracer_foundry", tracerShader, texTracer,
                FoundryOrange, coreIntensity: 2.3f, tailSmokeTint: new Color(0.55f, 0.46f, 0.38f, 0.55f));
            count++;

            // 地面防遮挡预警环（3050，深红高对比战术线）
            bundle.WarningGround = GetOrCreateMat("m_vfx_warning_ground", warningShader);
            SetTexIfHas(bundle.WarningGround, "_MainTex", texWarning);
            SetTexIfHas(bundle.WarningGround, "_BaseMap", texWarning);
            SetColorIfHas(bundle.WarningGround, "_BaseColor", AlertRed);
            SetFloatIfHas(bundle.WarningGround, "_Progress", 0.5f);
            SetFloatIfHas(bundle.WarningGround, "_ScanSpeed", 2.2f);
            SetFloatIfHas(bundle.WarningGround, "_PulseIntensity", 1.45f);
            SetFloatIfHas(bundle.WarningGround, "_FlashAlphaScale", 1.0f);
            bundle.WarningGround.renderQueue = 3050;
            bundle.WarningGround.enableInstancing = true;
            EditorUtility.SetDirty(bundle.WarningGround);
            count++;

            // 高压亮黄白电击电弧（严禁青蓝！极细锐利分叉，杜绝大白棒）
            bundle.ArcYellow = GetOrCreateMat("m_vfx_arc_yellow", arcBeamShader);
            SetTexIfHas(bundle.ArcYellow, "_MainTex", texArc);
            SetTexIfHas(bundle.ArcYellow, "_BaseMap", texArc);
            SetColorIfHas(bundle.ArcYellow, "_CoreColor", new Color(ElectricYellow.r * 2.4f, ElectricYellow.g * 2.4f, ElectricYellow.b * 2.4f, 1f));
            SetColorIfHas(bundle.ArcYellow, "_EdgeColor", new Color(1.0f * 1.1f, 0.92f * 1.1f, 0.35f * 1.1f, 1f));
            SetFloatIfHas(bundle.ArcYellow, "_ScrollSpeed", 5.8f);
            SetFloatIfHas(bundle.ArcYellow, "_JitterAmp", 0.12f);
            SetFloatIfHas(bundle.ArcYellow, "_JitterFreq", 22.0f);
            SetFloatIfHas(bundle.ArcYellow, "_ArcSharpness", 2.4f);
            SetFloatIfHas(bundle.ArcYellow, "_FlickerAmp", 0.45f);
            SetFloatIfHas(bundle.ArcYellow, "_Intensity", 2.2f);
            SetFloatIfHas(bundle.ArcYellow, "_FlashAlphaScale", 1.0f);
            bundle.ArcYellow.renderQueue = 3010;
            bundle.ArcYellow.enableInstancing = true;
            EditorUtility.SetDirty(bundle.ArcYellow);
            count++;

            // 玩家切割光束（青蓝，直束零抖动零闪烁）
            bundle.BeamCyan = GetOrCreateMat("m_vfx_beam_cyan", arcBeamShader);
            SetTexIfHas(bundle.BeamCyan, "_MainTex", texTracer);
            SetTexIfHas(bundle.BeamCyan, "_BaseMap", texTracer);
            SetColorIfHas(bundle.BeamCyan, "_CoreColor", new Color(0.84f, 0.98f, 1.0f, 1f) * 3.6f);
            SetColorIfHas(bundle.BeamCyan, "_EdgeColor", CyanPlayer * 2.4f);
            SetFloatIfHas(bundle.BeamCyan, "_ScrollSpeed", 6.5f);
            SetFloatIfHas(bundle.BeamCyan, "_JitterAmp", 0.0f);
            SetFloatIfHas(bundle.BeamCyan, "_JitterFreq", 10.0f);
            SetFloatIfHas(bundle.BeamCyan, "_ArcSharpness", 1.0f);
            SetFloatIfHas(bundle.BeamCyan, "_FlickerAmp", 0.0f);
            SetFloatIfHas(bundle.BeamCyan, "_Intensity", 3.0f);
            SetFloatIfHas(bundle.BeamCyan, "_FlashAlphaScale", 1.0f);
            bundle.BeamCyan.renderQueue = 3010;
            bundle.BeamCyan.enableInstancing = true;
            EditorUtility.SetDirty(bundle.BeamCyan);
            count++;

            // 工业机油污渍贴花（优先复用 UrpGroundScarLit，接收主光阴影，弱光泽漆黑真实油污）
            bundle.OilSlick = GetOrCreateMat("m_vfx_oil_slick", groundScarShader != null ? groundScarShader : urpLitShader);
            SetTexIfHas(bundle.OilSlick, "_BaseMap", texOil);
            SetColorIfHas(bundle.OilSlick, "_BaseColor", new Color(0.042f, 0.045f, 0.052f, 0.92f));
            SetFloatIfHas(bundle.OilSlick, "_Smoothness", 0.38f);
            SetFloatIfHas(bundle.OilSlick, "_Metallic", 0.12f);
            SetFloatIfHas(bundle.OilSlick, "_EdgeInner", 0.42f);
            SetFloatIfHas(bundle.OilSlick, "_EdgeOuter", 0.95f);
            SetFloatIfHas(bundle.OilSlick, "_NoiseAmp", 0.24f);
            SetFloatIfHas(bundle.OilSlick, "_FlashAlphaScale", 1.0f);
            bundle.OilSlick.enableInstancing = true;
            EditorUtility.SetDirty(bundle.OilSlick);
            count++;

            // 焦黑金属弹片碎块
            bundle.ShrapnelMetal = GetOrCreateMat("m_vfx_shrapnel_metal", urpLitShader);
            SetColorIfHas(bundle.ShrapnelMetal, "_BaseColor", new Color(0.14f, 0.13f, 0.12f, 1f));
            SetFloatIfHas(bundle.ShrapnelMetal, "_Metallic", 0.72f);
            SetFloatIfHas(bundle.ShrapnelMetal, "_Smoothness", 0.36f);
            SetColorIfHas(bundle.ShrapnelMetal, "_EmissionColor", new Color(0.85f, 0.26f, 0.05f, 1f));
            bundle.ShrapnelMetal.EnableKeyword("_EMISSION");
            bundle.ShrapnelMetal.enableInstancing = true;
            EditorUtility.SetDirty(bundle.ShrapnelMetal);
            count++;

            // 辅助粒子材质（火星、V2 光学耀芒/熔池/物理枪口焰/泥尘气浪环、碎块细烟丝）
            bundle.SparkHot = CreateParticleUnlitMat("m_vfx_spark_hot", urpParticleUnlit, texSpark,
                new Color(1.0f * 2.6f, 0.82f * 2.6f, 0.44f * 2.6f, 1f), additive: true);
            bundle.SparkCyan = CreateParticleUnlitMat("m_vfx_spark_cyan", urpParticleUnlit, texSpark,
                new Color(CyanPlayer.r * 2.4f, CyanPlayer.g * 2.4f, CyanPlayer.b * 2.4f, 1f), additive: true);
            bundle.SparkElectric = CreateParticleUnlitMat("m_vfx_spark_electric", urpParticleUnlit, texSpark,
                new Color(1.0f * 3.0f, 0.98f * 3.0f, 0.78f * 3.0f, 1f), additive: true);
            bundle.ShockRing = CreateParticleUnlitMat("m_vfx_shock_ring", urpParticleUnlit, texRing,
                new Color(0.56f, 0.50f, 0.44f, 0.55f), additive: false);
            bundle.DustShockwave = CreateParticleUnlitMat("m_vfx_dust_shockwave", urpParticleUnlit, texRing,
                new Color(0.50f, 0.44f, 0.38f, 0.62f), additive: false);
            bundle.BeamFlareCyan = CreateParticleUnlitMat("m_vfx_beam_flare_cyan", urpParticleUnlit, texBeamFlare != null ? texBeamFlare : texGlow,
                new Color(CyanPlayer.r * 2.5f, CyanPlayer.g * 2.5f, CyanPlayer.b * 2.5f, 1f), additive: true);
            bundle.MoltenSpot = CreateParticleUnlitMat("m_vfx_molten_spot", urpParticleUnlit, texMoltenSpot != null ? texMoltenSpot : texGlow,
                new Color(2.6f, 0.72f, 0.12f, 1f), additive: true);
            bundle.MuzzleFlashPhys = CreateParticleUnlitMat("m_vfx_muzzle_flash_phys", urpParticleUnlit, texMuzzleFlash != null ? texMuzzleFlash : texGlow,
                new Color(2.6f, 1.45f, 0.55f, 1f), additive: true);
            bundle.SmokeRibbon = CreateParticleUnlitMat("m_vfx_shrapnel_smoke_ribbon", urpParticleUnlit, texGlow,
                new Color(0.18f, 0.17f, 0.16f, 0.92f), additive: false);
            count += 9;

            return bundle;
        }

        private static Material CreateOrUpdateSixWayMat(
            string matName,
            Shader shader,
            string prefix,
            Color smokeTint,
            Color shadowTint,
            float sunBoost,
            float ambientBoost,
            float fireIntensity,
            Color fireColorCool,
            Color fireColorMid,
            Color fireColorHot,
            Texture2D fireNoiseTex,
            float fireNoiseScale,
            float fireScrollSpeed,
            float fireErosion,
            float sootOcclusion,
            float fireLifeCooling,
            float softFade,
            float alphaClip,
            bool castShadow,
            float castShadowCutoff,
            List<string> missing)
        {
            Material mat = GetOrCreateMat(matName, shader);
            Texture2D pos = LoadTex($"{SixWayTexDir}/{prefix}_6way_pos.png", missing);
            Texture2D neg = LoadTex($"{SixWayTexDir}/{prefix}_6way_neg.png", missing);

            SetTexIfHas(mat, "_PosMap", pos);
            SetTexIfHas(mat, "_NegMap", neg);
            SetTexIfHas(mat, "_BaseMap", pos);
            SetTexIfHas(mat, "_FireNoiseMap", fireNoiseTex);
            SetFloatIfHas(mat, "_GridCols", 8f);
            SetFloatIfHas(mat, "_GridRows", 8f);
            SetColorIfHas(mat, "_SmokeTint", smokeTint);
            SetColorIfHas(mat, "_ShadowTint", shadowTint);
            SetFloatIfHas(mat, "_SunBoost", sunBoost);
            SetFloatIfHas(mat, "_AmbientBoost", ambientBoost);
            SetColorIfHas(mat, "_FireColorHot", fireColorHot);
            SetColorIfHas(mat, "_FireColorMid", fireColorMid);
            SetColorIfHas(mat, "_FireColorCool", fireColorCool);
            SetFloatIfHas(mat, "_FireIntensity", fireIntensity);
            SetFloatIfHas(mat, "_FireNoiseScale", fireNoiseScale);
            SetFloatIfHas(mat, "_FireScrollSpeed", fireScrollSpeed);
            SetFloatIfHas(mat, "_FireErosion", fireErosion);
            SetFloatIfHas(mat, "_SootOcclusion", sootOcclusion);
            SetFloatIfHas(mat, "_FireLifeCooling", fireLifeCooling);
            SetFloatIfHas(mat, "_SoftFade", softFade);
            SetFloatIfHas(mat, "_AlphaClip", alphaClip);
            SetFloatIfHas(mat, "_FlashAlphaScale", 1.0f);
            SetFloatIfHas(mat, "_CastShadowCutoff", castShadowCutoff);

            mat.renderQueue = 3000;
            mat.enableInstancing = true;
            if (mat.HasProperty("_SoftParticlesEnabled"))
            {
                mat.SetFloat("_SoftParticlesEnabled", 1f);
                mat.EnableKeyword("_SOFTPARTICLES_ON");
            }
            if (mat.HasProperty("_EnableShadow"))
            {
                mat.SetFloat("_EnableShadow", castShadow ? 1f : 0f);
            }
            if (mat.FindPass("ShadowCaster") >= 0)
            {
                mat.SetShaderPassEnabled("ShadowCaster", castShadow);
            }

            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static Material CreateOrUpdateTracerMat(
            string matName,
            Shader shader,
            Texture2D maskTex,
            Color baseColor,
            float coreIntensity,
            Color tailSmokeTint)
        {
            Material mat = GetOrCreateMat(matName, shader);
            SetTexIfHas(mat, "_MainTex", maskTex);
            SetTexIfHas(mat, "_BaseMap", maskTex);
            SetColorIfHas(mat, "_BaseColor", baseColor);
            SetFloatIfHas(mat, "_CoreIntensity", coreIntensity);
            SetColorIfHas(mat, "_TailSmokeTint", tailSmokeTint);
            SetFloatIfHas(mat, "_FlashAlphaScale", 1.0f);
            mat.renderQueue = 3005;
            mat.enableInstancing = true;
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static Material CreateParticleUnlitMat(string matName, Shader shader, Texture2D tex, Color tint, bool additive)
        {
            Material mat = GetOrCreateMat(matName, shader);
            SetTexIfHas(mat, "_BaseMap", tex);
            SetColorIfHas(mat, "_BaseColor", tint);
            SetColorIfHas(mat, "_Color", tint);
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", additive ? 2f : 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", additive ? (float)BlendMode.One : (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            if (mat.HasProperty("_SoftParticlesEnabled"))
            {
                mat.SetFloat("_SoftParticlesEnabled", 1f);
                mat.EnableKeyword("_SOFTPARTICLES_ON");
            }
            mat.renderQueue = additive ? 3008 : 3000;
            mat.enableInstancing = true;
            EditorUtility.SetDirty(mat);
            return mat;
        }

        // ── Step 3: 加载 6 个特效低模 ──

        private static MeshBundle LoadMeshes(List<string> missing)
        {
            return new MeshBundle
            {
                TracerBolt = LoadFbxMesh($"{MeshDir}/vfx_mesh_tracer_bolt.fbx", missing),
                HeavyShell = LoadFbxMesh($"{MeshDir}/vfx_mesh_heavy_shell.fbx", missing),
                ShrapnelChunk = LoadFbxMesh($"{MeshDir}/vfx_mesh_shrapnel_chunk.fbx", missing),
                ShockRing = LoadFbxMesh($"{MeshDir}/vfx_mesh_shock_ring.fbx", missing),
                CuttingBeam = LoadFbxMesh($"{MeshDir}/vfx_mesh_cutting_beam.fbx", missing),
                HexDome = LoadFbxMesh($"{MeshDir}/vfx_mesh_hex_dome.fbx", missing),
            };
        }

        // ── Step 4: 按 4 大标杆配方重建 9 个正式 Prefab（严禁 Camera/Light/AudioListener/Animator/销毁脚本） ──

        private static int BuildBenchmarkPrefabs(MaterialBundle mats, MeshBundle meshes, List<string> missing)
        {
            int rebuilt = 0;

            // 标杆 1：玩家连射曳光弹道 + 利落枪口/命中火花与轻尘（≤0.5s）
            SavePrefab("vfx_carrier_projectile", root => BuildCarrierProjectile(root, mats, meshes)); rebuilt++;
            SavePrefab("vfx_attack_muzzle", root => BuildAttackMuzzle(root, mats)); rebuilt++;
            SavePrefab("vfx_attack_hit", root => BuildAttackHit(root, mats)); rebuilt++;

            // 标杆 2：重炮低模弹体 + 弯曲 6-Way 烟轨 + 5 层多向光照爆炸
            SavePrefab("vfx_carrier_heavy", root => BuildCarrierHeavy(root, mats, meshes)); rebuilt++;
            SavePrefab("vfx_attack_explosion", root => BuildAttackExplosion(root, mats, meshes)); rebuilt++;

            // 标杆 3：3050 防遮挡地面警报红预警环（≥1.0s）
            SavePrefab("vfx_warning_ground", root => BuildWarningGround(root, mats, meshes)); rebuilt++;

            // 标杆 4：油污燃爆 / 连锁爆燃火墙 / 高压亮黄白电击短路（严禁青蓝！）
            SavePrefab("vfx_reaction_fuel_blast", root => BuildFuelBlast(root, mats, meshes)); rebuilt++;
            SavePrefab("vfx_reaction_deflagrate", root => BuildDeflagrate(root, mats, meshes)); rebuilt++;
            SavePrefab("vfx_reaction_short_circuit", root => BuildShortCircuit(root, mats, meshes)); rebuilt++;

            return rebuilt;
        }

        // ── 标杆 1 ──

        private static void BuildCarrierProjectile(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            AddMeshChild(root, "TracerMesh", meshes.TracerBolt, mats.TracerCyan, Vector3.zero, Quaternion.identity, new Vector3(0.24f, 0.24f, 0.85f));

            ParticleSystem trail = CreatePsChild(root, "LightTailDust", 0.35f, looping: true, mats.DustLight6Way);
            ConfigureSixWayPs(trail, maxParticles: 10, startLifeMin: 0.22f, startLifeMax: 0.35f,
                startSpeedMin: 0.1f, startSpeedMax: 0.4f, startSizeMin: 0.18f, startSizeMax: 0.32f,
                burstCount: 0, rateOverTime: 0f, rateOverDistance: 3.5f, gravityMod: -0.05f,
                startColor: new Color(0.75f, 0.85f, 0.90f, 0.55f), worldSpace: true);
        }

        private static void BuildAttackMuzzle(GameObject root, MaterialBundle mats)
        {
            // 注意：M4PresentationValidate 3e-2 检查 systems[0].main.startColor alpha 在降闪后 ≈ 0.45，
            // 因此第一个 ParticleSystem 的基础 startColor Alpha 必须保持 1.0！
            ParticleSystem sparks = CreatePsChild(root, "MuzzleSparks", 0.24f, looping: false, mats.SparkHot);
            ConfigureBasicPs(sparks, maxParticles: 20, startLifeMin: 0.08f, startLifeMax: 0.18f,
                startSpeedMin: 8f, startSpeedMax: 16f, startSizeMin: 0.045f, startSizeMax: 0.095f,
                burstCount: 16, coneAngle: 20f, coneRadius: 0.04f, gravityMod: 0.30f,
                startColor: new Color(1.0f, 0.92f, 0.68f, 1.0f), stretched: true, lengthScale: 3.4f);
            var sparksShape = sparks.shape;
            sparksShape.rotation = Vector3.zero;

            // 3 层交叉 0.07s 制退器三向物理枪口焰（绑定 m_vfx_muzzle_flash_phys，局部轴向 +Z 喷出）
            Mesh quadMesh = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            float[] rolls = { 0f, 60f, -60f };
            for (int i = 0; i < rolls.Length; i++)
            {
                ParticleSystem flash = CreatePsChild(root, $"MuzzleFlashPhys_{i}", 0.12f, looping: false, mats.MuzzleFlashPhys);
                flash.transform.localPosition = new Vector3(0f, 0f, 0.32f);
                flash.transform.localRotation = Quaternion.Euler(90f, 0f, rolls[i]);
                var fm = flash.main;
                fm.maxParticles = 1;
                fm.startLifetime = 0.07f;
                fm.startSpeed = 0f;
                fm.startSize = 0.92f + i * 0.08f;
                fm.startColor = new Color(1.0f, 0.92f, 0.78f, 1.0f);
                fm.simulationSpace = ParticleSystemSimulationSpace.Local;
                var fem = flash.emission;
                fem.rateOverTime = 0f;
                fem.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
                var fsh = flash.shape;
                fsh.enabled = false;
                var fpsr = flash.GetComponent<ParticleSystemRenderer>();
                if (quadMesh != null)
                {
                    fpsr.renderMode = ParticleSystemRenderMode.Mesh;
                    fpsr.mesh = quadMesh;
                    fpsr.alignment = ParticleSystemRenderSpace.Local;
                }
                else
                {
                    fpsr.renderMode = ParticleSystemRenderMode.Billboard;
                }
                SetSizeGrowFade(flash, 0.65f, 1.18f, fadeOutStart: 0.25f);
            }

            // 0.35s 6-Way 枪口轻烟
            ParticleSystem smoke = CreatePsChild(root, "MuzzleDustLight", 0.38f, looping: false, mats.DustLight6Way);
            ConfigureSixWayPs(smoke, maxParticles: 4, startLifeMin: 0.20f, startLifeMax: 0.35f,
                startSpeedMin: 0.9f, startSpeedMax: 2.3f, startSizeMin: 0.38f, startSizeMax: 0.72f,
                burstCount: 3, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.15f,
                startColor: new Color(0.86f, 0.83f, 0.78f, 0.68f), worldSpace: true);
            SetSizeGrowFade(smoke, 0.45f, 1.15f, fadeOutStart: 0.28f);
        }

        private static void BuildAttackHit(GameObject root, MaterialBundle mats)
        {
            // 24 颗金属跳弹高速细火星
            ParticleSystem sparks = CreatePsChild(root, "HitSparks", 0.34f, looping: false, mats.SparkHot);
            ConfigureBasicPs(sparks, maxParticles: 28, startLifeMin: 0.12f, startLifeMax: 0.28f,
                startSpeedMin: 5.5f, startSpeedMax: 12.5f, startSizeMin: 0.045f, startSizeMax: 0.10f,
                burstCount: 24, coneAngle: 68f, coneRadius: 0.06f, gravityMod: 0.95f,
                startColor: new Color(1.0f, 0.88f, 0.56f, 1.0f), stretched: true, lengthScale: 3.0f);

            // 0.08s 击中炽白闪芯
            ParticleSystem core = CreatePsChild(root, "HitHotCore", 0.12f, looping: false, mats.MoltenSpot);
            var cm = core.main;
            cm.maxParticles = 1;
            cm.startLifetime = 0.08f;
            cm.startSpeed = 0f;
            cm.startSize = 0.65f;
            cm.startColor = new Color(1.0f, 0.94f, 0.74f, 1.0f);
            cm.simulationSpace = ParticleSystemSimulationSpace.World;
            var cem = core.emission;
            cem.rateOverTime = 0f;
            cem.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
            var csh = core.shape;
            csh.enabled = false;
            SetSizeGrowFade(core, 0.55f, 1.25f, fadeOutStart: 0.20f);

            // 0.38s 6-Way 灰尘小烟团
            ParticleSystem dust = CreatePsChild(root, "HitLightDust", 0.42f, looping: false, mats.DustLight6Way);
            ConfigureSixWayPs(dust, maxParticles: 4, startLifeMin: 0.22f, startLifeMax: 0.38f,
                startSpeedMin: 0.4f, startSpeedMax: 1.4f, startSizeMin: 0.48f, startSizeMax: 0.85f,
                burstCount: 3, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.18f,
                startColor: new Color(0.80f, 0.76f, 0.70f, 0.74f), worldSpace: true);
            SetSizeGrowFade(dust, 0.50f, 1.25f, fadeOutStart: 0.28f);
        }

        // ── 标杆 2 ──

        private static void BuildCarrierHeavy(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            AddMeshChild(root, "HeavyShellMesh", meshes.HeavyShell, mats.TracerFoundry, Vector3.zero, Quaternion.identity, new Vector3(0.85f, 0.85f, 1.0f));

            // 密排 6-Way 立体烟团
            ParticleSystem plume = CreatePsChild(root, "CurvedSmokeTrail6Way", 3.5f, looping: true, mats.SmokeTrail6Way);
            ConfigureSixWayPs(plume, maxParticles: 56, startLifeMin: 1.8f, startLifeMax: 2.8f,
                startSpeedMin: 0.12f, startSpeedMax: 0.42f, startSizeMin: 0.80f, startSizeMax: 1.35f,
                burstCount: 0, rateOverTime: 18f, rateOverDistance: 6.5f, gravityMod: -0.10f,
                startColor: new Color(0.76f, 0.74f, 0.72f, 0.88f), worldSpace: true);
            SetSizeGrowFade(plume, 0.55f, 1.65f, fadeOutStart: 0.45f);

            // 连续平滑烟带 TrailRenderer（低饱和灰烟，丝滑无断点）
            var ribbonGo = new GameObject("ContinuousSmokeRibbon");
            ribbonGo.transform.SetParent(root.transform, false);
            var tr = ribbonGo.AddComponent<TrailRenderer>();
            tr.sharedMaterial = mats.SmokeRibbon;
            tr.time = 1.6f;
            tr.minVertexDistance = 0.08f;
            tr.startWidth = 0.34f;
            tr.endWidth = 0.04f;
            tr.numCornerVertices = 2;
            tr.numCapVertices = 2;
            tr.shadowCastingMode = ShadowCastingMode.Off;
            tr.receiveShadows = false;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(new Color(0.46f, 0.44f, 0.42f), 0f), new GradientColorKey(new Color(0.28f, 0.28f, 0.30f), 1f) },
                new[] { new GradientAlphaKey(0.62f, 0f), new GradientAlphaKey(0.32f, 0.5f), new GradientAlphaKey(0f, 1f) });
            tr.colorGradient = grad;

            // 炮尾小火芯
            ParticleSystem tailCore = CreatePsChild(root, "ShellTailCore", 0.5f, looping: true, mats.MoltenSpot);
            tailCore.transform.localPosition = new Vector3(0f, 0f, -0.45f);
            var tm = tailCore.main;
            tm.maxParticles = 4;
            tm.startLifetime = 0.08f;
            tm.startSpeed = 0f;
            tm.startSize = 0.34f;
            tm.startColor = new Color(1.0f, 0.82f, 0.46f, 0.92f);
            tm.simulationSpace = ParticleSystemSimulationSpace.Local;
            var tem = tailCore.emission;
            tem.rateOverTime = 24f;
            var tsh = tailCore.shape;
            tsh.enabled = false;
        }

        private static void BuildAttackExplosion(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            // 层 1：0.55s 高频涡旋撕裂火球（快速退烧，绝无圆黄球）
            ParticleSystem fireCore = CreatePsChild(root, "FireCore6Way", 0.70f, looping: false, mats.FireDeflagrate6Way);
            ConfigureSixWayPs(fireCore, maxParticles: 4, startLifeMin: 0.36f, startLifeMax: 0.55f,
                startSpeedMin: 0.35f, startSpeedMax: 1.15f, startSizeMin: 1.2f, startSizeMax: 1.9f,
                burstCount: 3, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.15f,
                startColor: new Color(1.0f, 0.86f, 0.64f, 0.96f), worldSpace: true);
            SetSizeGrowFade(fireCore, 0.50f, 1.22f, fadeOutStart: 0.22f);

            // 层 2：3.5~5.0s 多向光照翻滚浓烟柱（保留完美 6-Way！）
            ParticleSystem smokeCol = CreatePsChild(root, "HeavySmokeColumn6Way", 5.2f, looping: false, mats.SmokeHeavy6Way);
            ConfigureSixWayPs(smokeCol, maxParticles: 6, startLifeMin: 3.5f, startLifeMax: 5.0f,
                startSpeedMin: 0.45f, startSpeedMax: 1.15f, startSizeMin: 2.8f, startSizeMax: 4.0f,
                burstCount: 5, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.10f,
                startColor: new Color(0.86f, 0.84f, 0.82f, 0.96f), worldSpace: true);
            var smShape = smokeCol.shape;
            smShape.shapeType = ParticleSystemShapeType.Cone;
            smShape.angle = 26f;
            smShape.radius = 0.75f;
            smShape.rotation = new Vector3(-90f, 0f, 0f);
            SetSizeGrowFade(smokeCol, 0.45f, 1.45f, fadeOutStart: 0.45f);

            // 层 3：18 颗极小碎块甩出极细长锐利黑烟丝（width 0.11→0.02, lifetime=0.85s, 还原 Defilade 放射状烟丝！）
            ParticleSystem shrapnel = CreatePsChild(root, "ShrapnelChunksWithTrails", 2.0f, looping: false, mats.ShrapnelMetal);
            var shMain = shrapnel.main;
            shMain.duration = 2.0f;
            shMain.loop = false;
            shMain.maxParticles = 18;
            shMain.startLifetime = new ParticleSystem.MinMaxCurve(0.95f, 1.65f);
            shMain.startSpeed = new ParticleSystem.MinMaxCurve(9.0f, 17.5f);
            shMain.startSize = new ParticleSystem.MinMaxCurve(0.07f, 0.14f);
            shMain.startRotation3D = true;
            shMain.startRotationX = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            shMain.startRotationY = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            shMain.startRotationZ = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            shMain.gravityModifier = 1.60f;
            shMain.simulationSpace = ParticleSystemSimulationSpace.World;
            shMain.playOnAwake = true;
            var shEm = shrapnel.emission;
            shEm.rateOverTime = 0f;
            shEm.SetBursts(new[] { new ParticleSystem.Burst(0f, 18) });
            var shShape = shrapnel.shape;
            shShape.shapeType = ParticleSystemShapeType.Hemisphere;
            shShape.radius = 0.35f;
            shShape.rotation = new Vector3(-90f, 0f, 0f);
            var shRot = shrapnel.rotationOverLifetime;
            shRot.enabled = true;
            shRot.separateAxes = true;
            shRot.x = new ParticleSystem.MinMaxCurve(-8f, 8f);
            shRot.y = new ParticleSystem.MinMaxCurve(-8f, 8f);
            var shPsr = shrapnel.GetComponent<ParticleSystemRenderer>();
            if (meshes.ShrapnelChunk != null)
            {
                shPsr.renderMode = ParticleSystemRenderMode.Mesh;
                shPsr.mesh = meshes.ShrapnelChunk;
                shPsr.alignment = ParticleSystemRenderSpace.World;
            }
            shPsr.trailMaterial = mats.SmokeRibbon;
            var shTrails = shrapnel.trails;
            shTrails.enabled = true;
            shTrails.mode = ParticleSystemTrailMode.PerParticle;
            shTrails.worldSpace = true;
            shTrails.lifetime = 0.85f;
            shTrails.minVertexDistance = 0.10f;
            shTrails.widthOverTrail = new ParticleSystem.MinMaxCurve(0.11f, AnimationCurve.Linear(0f, 1f, 1f, 0.18f));
            shTrails.colorOverLifetime = MakeAlphaGradient(new Color(0.16f, 0.15f, 0.15f, 0.92f), 0.28f);

            // 层 4：低矮扩张灰褐泥尘气浪环（绑定 m_vfx_dust_shockwave，彻底删除假光橙塑料圈！）
            ParticleSystem shock = CreatePsChild(root, "GroundDustShockRing", 0.72f, looping: false, mats.DustShockwave);
            shock.transform.localPosition = new Vector3(0f, 0.18f, 0f);
            var scMain = shock.main;
            scMain.duration = 0.70f;
            scMain.loop = false;
            scMain.maxParticles = 1;
            scMain.startLifetime = 0.62f;
            scMain.startSpeed = 0f;
            scMain.startSize = 1.7f;
            scMain.startColor = new Color(0.72f, 0.66f, 0.58f, 0.62f);
            scMain.playOnAwake = true;
            var scEm = shock.emission;
            scEm.rateOverTime = 0f;
            scEm.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
            var scShape = shock.shape;
            scShape.enabled = false;
            var scPsr = shock.GetComponent<ParticleSystemRenderer>();
            scPsr.renderMode = meshes.ShockRing != null ? ParticleSystemRenderMode.Mesh : ParticleSystemRenderMode.Billboard;
            if (meshes.ShockRing != null)
            {
                scPsr.mesh = meshes.ShockRing;
                scPsr.alignment = ParticleSystemRenderSpace.World;
            }
            else
            {
                scPsr.alignment = ParticleSystemRenderSpace.Local;
                shock.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            }
            SetSizeGrowFade(shock, 0.30f, 2.35f, fadeOutStart: 0.18f);

            // 层 5：45 颗高速炽红余烬火星
            ParticleSystem embers = CreatePsChild(root, "HotEmbers", 1.8f, looping: false, mats.SparkHot);
            ConfigureBasicPs(embers, maxParticles: 48, startLifeMin: 0.65f, startLifeMax: 1.55f,
                startSpeedMin: 4.5f, startSpeedMax: 12.5f, startSizeMin: 0.05f, startSizeMax: 0.12f,
                burstCount: 45, coneAngle: 58f, coneRadius: 0.5f, gravityMod: 0.75f,
                startColor: new Color(1.0f, 0.72f, 0.30f, 1.0f), stretched: true, lengthScale: 2.8f);
        }

        // ── 标杆 3 ──

        private static void BuildWarningGround(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            // 使用标准水平 Quad 匹配 UrpWarningDecal 平面 UV（0..1 -> 径向 clip），避免与极坐标中空 ShockRing 冲突导致隐身。
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Object.DestroyImmediate(quad.GetComponent<Collider>());
            quad.name = "WarningRingOverlay";
            quad.transform.SetParent(root.transform, false);
            quad.transform.localPosition = new Vector3(0f, 0.12f, 0f);
            quad.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            quad.transform.localScale = new Vector3(5.2f, 5.2f, 1f);
            var mr = quad.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mats.WarningGround;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;

            // 加一个低开销不可见时长占位 ParticleSystem 兼容池检查
            ParticleSystem pulse = CreatePsChild(root, "WarningTimerPulse", 1.5f, looping: false, mats.WarningGround);
            var pm = pulse.main;
            pm.maxParticles = 1;
            pm.startLifetime = 1.5f;
            pm.startSpeed = 0f;
            pm.startSize = 0.01f;
            pm.startColor = new Color(AlertRed.r, AlertRed.g, AlertRed.b, 1.0f);
            var pe = pulse.emission;
            pe.rateOverTime = 0f;
            pe.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
            pulse.GetComponent<ParticleSystemRenderer>().enabled = false;
        }

        // ── 标杆 4 ──

        private static void BuildFuelBlast(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            // 地面油污贴花
            GameObject oil = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Object.DestroyImmediate(oil.GetComponent<Collider>());
            oil.name = "OilSlickDecal";
            oil.transform.SetParent(root.transform, false);
            oil.transform.localPosition = new Vector3(0f, 0.05f, 0f);
            oil.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            oil.transform.localScale = new Vector3(7.0f, 5.2f, 1f);
            oil.GetComponent<MeshRenderer>().sharedMaterial = mats.OilSlick;

            BuildDeflagrateCoreLayers(root, mats, meshes, fireBurst: 5, smokeBurst: 6);
        }

        private static void BuildDeflagrate(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            // 地面油污带
            GameObject oil = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Object.DestroyImmediate(oil.GetComponent<Collider>());
            oil.name = "OilTrailDecal";
            oil.transform.SetParent(root.transform, false);
            oil.transform.localPosition = new Vector3(0f, 0.05f, 0f);
            oil.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            oil.transform.localScale = new Vector3(8.5f, 3.6f, 1f);
            oil.GetComponent<MeshRenderer>().sharedMaterial = mats.OilSlick;

            BuildDeflagrateCoreLayers(root, mats, meshes, fireBurst: 6, smokeBurst: 5);
        }

        private static void BuildDeflagrateCoreLayers(GameObject root, MaterialBundle mats, MeshBundle meshes, int fireBurst, int smokeBurst)
        {
            // 紧贴油面的破碎暗橙红涡旋火舌（size 1.2..1.9, life 0.8..1.35, 零圆黄球！）
            ParticleSystem fireWave = CreatePsChild(root, "DeflagrateFireWall6Way", 1.8f, looping: false, mats.FireDeflagrate6Way);
            ConfigureSixWayPs(fireWave, maxParticles: 6, startLifeMin: 0.80f, startLifeMax: 1.35f,
                startSpeedMin: 0.5f, startSpeedMax: 1.6f, startSizeMin: 1.2f, startSizeMax: 1.9f,
                burstCount: fireBurst, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.18f,
                startColor: new Color(1.0f, 0.84f, 0.58f, 1.0f), worldSpace: true);
            var fwShape = fireWave.shape;
            fwShape.shapeType = ParticleSystemShapeType.Box;
            fwShape.scale = new Vector3(5.0f, 0.25f, 2.0f);
            SetSizeGrowFade(fireWave, 0.45f, 1.28f, fadeOutStart: 0.35f);

            // 6-Way 滚滚黑烟
            ParticleSystem blackSmoke = CreatePsChild(root, "DeflagrateSmoke6Way", 4.8f, looping: false, mats.SmokeHeavy6Way);
            ConfigureSixWayPs(blackSmoke, maxParticles: 6, startLifeMin: 3.0f, startLifeMax: 4.6f,
                startSpeedMin: 1.0f, startSpeedMax: 2.4f, startSizeMin: 2.8f, startSizeMax: 4.2f,
                burstCount: smokeBurst, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.20f,
                startColor: new Color(0.55f, 0.50f, 0.48f, 0.96f), worldSpace: true);
            var bsShape = blackSmoke.shape;
            bsShape.shapeType = ParticleSystemShapeType.Box;
            bsShape.scale = new Vector3(5.0f, 0.5f, 2.0f);
            SetSizeGrowFade(blackSmoke, 0.50f, 1.50f, fadeOutStart: 0.45f);

            // 爆裂火星
            ParticleSystem embers = CreatePsChild(root, "FuelEmbers", 1.8f, looping: false, mats.SparkHot);
            ConfigureBasicPs(embers, maxParticles: 36, startLifeMin: 0.60f, startLifeMax: 1.35f,
                startSpeedMin: 4.0f, startSpeedMax: 10.5f, startSizeMin: 0.05f, startSizeMax: 0.13f,
                burstCount: 30, coneAngle: 62f, coneRadius: 1.4f, gravityMod: 0.70f,
                startColor: new Color(1.0f, 0.68f, 0.26f, 1.0f), stretched: true, lengthScale: 2.8f);

            // 低矮灰褐泥尘气浪环（不使用发光塑料橙环！）
            ParticleSystem ring = CreatePsChild(root, "BlastDustWaveRing", 0.70f, looping: false, mats.DustShockwave);
            ring.transform.localPosition = new Vector3(0f, 0.16f, 0f);
            var rm = ring.main;
            rm.maxParticles = 1;
            rm.startLifetime = 0.56f;
            rm.startSpeed = 0f;
            rm.startSize = 1.8f;
            rm.startColor = new Color(0.68f, 0.62f, 0.55f, 0.56f);
            var re = ring.emission;
            re.rateOverTime = 0f;
            re.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
            var rsh = ring.shape;
            rsh.enabled = false;
            var rpsr = ring.GetComponent<ParticleSystemRenderer>();
            if (meshes.ShockRing != null)
            {
                rpsr.renderMode = ParticleSystemRenderMode.Mesh;
                rpsr.mesh = meshes.ShockRing;
                rpsr.alignment = ParticleSystemRenderSpace.World;
            }
            else
            {
                rpsr.renderMode = ParticleSystemRenderMode.Billboard;
                rpsr.alignment = ParticleSystemRenderSpace.Local;
                ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            }
            SetSizeGrowFade(ring, 0.30f, 2.05f, fadeOutStart: 0.18f);
        }

        private static void BuildShortCircuit(GameObject root, MaterialBundle mats, MeshBundle meshes)
        {
            // 严禁青蓝与粗大 2.6m Quad！改用紧凑 0.75~1.25m 极细交叉电弧丝片
            float[] arcWidths = { 1.05f, 1.22f, 0.82f, 0.96f };
            float[] arcHeights = { 0.28f, 0.24f, 0.22f, 0.26f };
            float[] arcPitches = { -18f, 14f, -10f, 22f };
            float[] arcYaws = { -35f, 28f, 82f, -76f };
            float[] arcRolls = { 14f, -22f, 10f, -12f };
            Vector3[] arcOffsets =
            {
                new Vector3(0.0f, 0.65f, 0.0f),
                new Vector3(0.18f, 0.82f, -0.10f),
                new Vector3(-0.16f, 0.52f, 0.14f),
                new Vector3(0.08f, 0.92f, 0.08f),
            };
            for (int i = 0; i < arcWidths.Length; i++)
            {
                var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                Object.DestroyImmediate(quad.GetComponent<Collider>());
                quad.name = $"FineElectricArc_{i}";
                quad.transform.SetParent(root.transform, false);
                quad.transform.localPosition = arcOffsets[i];
                quad.transform.localRotation = Quaternion.Euler(arcPitches[i], arcYaws[i], arcRolls[i]);
                quad.transform.localScale = new Vector3(arcWidths[i], arcHeights[i], 1f);
                var mr = quad.GetComponent<MeshRenderer>();
                mr.sharedMaterial = mats.ArcYellow;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }

            // 45 颗密集尖锐亮黄白焊花火星
            ParticleSystem weldSparks = CreatePsChild(root, "HighVoltageWeldSparks", 0.90f, looping: false, mats.SparkElectric);
            ConfigureBasicPs(weldSparks, maxParticles: 48, startLifeMin: 0.18f, startLifeMax: 0.58f,
                startSpeedMin: 6.0f, startSpeedMax: 14.5f, startSizeMin: 0.05f, startSizeMax: 0.12f,
                burstCount: 45, coneAngle: 88f, coneRadius: 0.25f, gravityMod: 1.25f,
                startColor: new Color(1.0f, 0.98f, 0.78f, 1.0f), stretched: true, lengthScale: 3.8f);

            // 细缕 6-Way 臭氧青灰烟（零青蓝发光）
            ParticleSystem ozone = CreatePsChild(root, "OzoneDustLight6Way", 0.95f, looping: false, mats.DustLight6Way);
            ConfigureSixWayPs(ozone, maxParticles: 3, startLifeMin: 0.45f, startLifeMax: 0.85f,
                startSpeedMin: 0.35f, startSpeedMax: 0.95f, startSizeMin: 0.55f, startSizeMax: 0.95f,
                burstCount: 2, rateOverTime: 0f, rateOverDistance: 0f, gravityMod: -0.25f,
                startColor: new Color(0.68f, 0.71f, 0.76f, 0.48f), worldSpace: true);
            SetSizeGrowFade(ozone, 0.45f, 1.28f, fadeOutStart: 0.35f);
        }

        // ── 辅助方法 ──

        private static GameObject AddMeshChild(GameObject parent, string name, Mesh mesh, Material mat,
            Vector3 localPos, Quaternion localRot, Vector3 localScale)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent.transform, false);
            go.transform.localPosition = localPos;
            go.transform.localRotation = localRot;
            go.transform.localScale = localScale;
            if (mesh != null)
            {
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
            return go;
        }

        private static ParticleSystem CreatePsChild(GameObject parent, string name, float duration, bool looping, Material mat)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent.transform, false);
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration = duration;
            main.loop = looping;
            main.playOnAwake = true;
            var psr = go.GetComponent<ParticleSystemRenderer>();
            psr.sharedMaterial = mat;
            psr.shadowCastingMode = ShadowCastingMode.Off;
            psr.receiveShadows = false;
            return ps;
        }

        private static void ConfigureSixWayPs(
            ParticleSystem ps,
            int maxParticles,
            float startLifeMin,
            float startLifeMax,
            float startSpeedMin,
            float startSpeedMax,
            float startSizeMin,
            float startSizeMax,
            int burstCount,
            float rateOverTime,
            float rateOverDistance,
            float gravityMod,
            Color startColor,
            bool worldSpace)
        {
            var main = ps.main;
            main.maxParticles = maxParticles;
            main.startLifetime = new ParticleSystem.MinMaxCurve(startLifeMin, startLifeMax);
            main.startSpeed = new ParticleSystem.MinMaxCurve(startSpeedMin, startSpeedMax);
            main.startSize = new ParticleSystem.MinMaxCurve(startSizeMin, startSizeMax);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.startColor = startColor;
            main.gravityModifier = gravityMod;
            main.simulationSpace = worldSpace ? ParticleSystemSimulationSpace.World : ParticleSystemSimulationSpace.Local;

            var em = ps.emission;
            em.rateOverTime = rateOverTime;
            em.rateOverDistance = rateOverDistance;
            if (burstCount > 0)
            {
                em.SetBursts(new[] { new ParticleSystem.Burst(0f, burstCount) });
            }

            var tsa = ps.textureSheetAnimation;
            tsa.enabled = true;
            tsa.mode = ParticleSystemAnimationMode.Grid;
            tsa.numTilesX = 8;
            tsa.numTilesY = 8;
            tsa.animation = ParticleSystemAnimationType.WholeSheet;
            tsa.frameOverTime = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0f, 1f, 0.999f));
            tsa.cycleCount = 1;

            var psr = ps.GetComponent<ParticleSystemRenderer>();
            psr.renderMode = ParticleSystemRenderMode.Billboard;
            psr.SetActiveVertexStreams(SixWayVertexStreams);
            if (psr.sharedMaterial != null && psr.sharedMaterial.FindPass("ShadowCaster") >= 0)
            {
                bool casts = psr.sharedMaterial.GetShaderPassEnabled("ShadowCaster");
                psr.shadowCastingMode = casts ? ShadowCastingMode.On : ShadowCastingMode.Off;
            }
        }

        private static void ConfigureBasicPs(
            ParticleSystem ps,
            int maxParticles,
            float startLifeMin,
            float startLifeMax,
            float startSpeedMin,
            float startSpeedMax,
            float startSizeMin,
            float startSizeMax,
            int burstCount,
            float coneAngle,
            float coneRadius,
            float gravityMod,
            Color startColor,
            bool stretched,
            float lengthScale)
        {
            var main = ps.main;
            main.maxParticles = maxParticles;
            main.startLifetime = new ParticleSystem.MinMaxCurve(startLifeMin, startLifeMax);
            main.startSpeed = new ParticleSystem.MinMaxCurve(startSpeedMin, startSpeedMax);
            main.startSize = new ParticleSystem.MinMaxCurve(startSizeMin, startSizeMax);
            main.startColor = startColor;
            main.gravityModifier = gravityMod;
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            var em = ps.emission;
            em.rateOverTime = 0f;
            em.SetBursts(new[] { new ParticleSystem.Burst(0f, burstCount) });

            var sh = ps.shape;
            sh.shapeType = ParticleSystemShapeType.Cone;
            sh.angle = coneAngle;
            sh.radius = coneRadius;
            sh.rotation = new Vector3(-90f, 0f, 0f);

            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = MakeAlphaGradient(Color.white, 0.35f);

            var psr = ps.GetComponent<ParticleSystemRenderer>();
            if (stretched)
            {
                psr.renderMode = ParticleSystemRenderMode.Stretch;
                psr.lengthScale = lengthScale;
                psr.velocityScale = 0.08f;
            }
            else
            {
                psr.renderMode = ParticleSystemRenderMode.Billboard;
            }
        }

        private static void SetSizeGrowFade(ParticleSystem ps, float startMul, float endMul, float fadeOutStart)
        {
            var sz = ps.sizeOverLifetime;
            sz.enabled = true;
            sz.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, startMul, 1f, endMul));

            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = MakeAlphaGradient(Color.white, fadeOutStart);
        }

        private static ParticleSystem.MinMaxGradient MakeAlphaGradient(Color rgb, float fadeOutStart)
        {
            var g = new Gradient();
            g.SetKeys(
                new[] { new GradientColorKey(rgb, 0f), new GradientColorKey(rgb, 1f) },
                new[]
                {
                    new GradientAlphaKey(0f, 0f),
                    new GradientAlphaKey(rgb.a, 0.08f),
                    new GradientAlphaKey(rgb.a, Mathf.Clamp(fadeOutStart, 0.1f, 0.85f)),
                    new GradientAlphaKey(0f, 1f),
                });
            return new ParticleSystem.MinMaxGradient(g);
        }

        private static void SavePrefab(string prefabName, Action<GameObject> buildAction)
        {
            string folder = $"{EffectsRoot}/{prefabName}";
            EnsureFolder(folder);
            string prefabPath = $"{folder}/{prefabName}.prefab";

            var root = new GameObject(prefabName);
            try
            {
                buildAction(root);
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        private static Shader FindRequiredShader(string preferredName, string fallbackName, List<string> missing)
        {
            Shader s = Shader.Find(preferredName);
            if (s != null)
            {
                return s;
            }
            missing.Add($"缺少着色器：{preferredName}（暂回退 {fallbackName}）");
            return Shader.Find(fallbackName) ?? Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Sprites/Default");
        }

        private static Material GetOrCreateMat(string matName, Shader shader)
        {
            string path = $"{MatDir}/{matName}.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(shader) { name = matName };
                AssetDatabase.CreateAsset(mat, path);
            }
            else if (mat.shader != shader)
            {
                mat.shader = shader;
            }
            return mat;
        }

        private static Texture2D LoadTex(string path, List<string> missing)
        {
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (tex == null)
            {
                missing.Add($"缺少贴图：{path}");
            }
            return tex;
        }

        private static Mesh LoadFbxMesh(string path, List<string> missing)
        {
            GameObject fbx = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (fbx != null)
            {
                var mf = fbx.GetComponentInChildren<MeshFilter>(true);
                if (mf != null && mf.sharedMesh != null)
                {
                    return mf.sharedMesh;
                }
            }
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh == null)
            {
                missing.Add($"缺少低模 FBX：{path}");
            }
            return mesh;
        }

        private static void SetTexIfHas(Material m, string prop, Texture2D tex)
        {
            if (m != null && tex != null && m.HasProperty(prop)) m.SetTexture(prop, tex);
        }

        private static void SetColorIfHas(Material m, string prop, Color c)
        {
            if (m != null && m.HasProperty(prop)) m.SetColor(prop, c);
        }

        private static void SetFloatIfHas(Material m, string prop, float v)
        {
            if (m != null && m.HasProperty(prop)) m.SetFloat(prop, v);
        }

        private static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath))
            {
                return;
            }
            string[] parts = assetPath.Split('/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = $"{current}/{parts[i]}";
                if (!AssetDatabase.IsValidFolder(next))
                {
                    AssetDatabase.CreateFolder(current, parts[i]);
                }
                current = next;
            }
        }

        private static string ToAssetPath(string fullOrRelPath)
        {
            return fullOrRelPath.Replace('\\', '/');
        }
    }
}
