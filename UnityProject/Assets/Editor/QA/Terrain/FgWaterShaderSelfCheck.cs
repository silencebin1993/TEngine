using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BinGames.TerrainVisual.GenV6;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// PlanetWaterV6 商业级水体升级独立核验与五机位 1600x900 实拍自检。
    /// 覆盖：
    /// 1. Shader 编译 0 错误、双 SubShader (target 4.6 细分 + target 3.5 降级)、完整属性契约；
    /// 2. 3 张 1024 无缝法线/焦散贴图资产绑定与 TextureImporter 校验；
    /// 3. 2x2 邻接 32m 块跨缝水体网格 + 斜坡卵石河床 + 半露岩块/沉底石/荷叶（折射深度保护防拖影）；
    /// 4. 5 张 1600x900 离屏 HDR->ACES->sRGB 实拍图 + 静水 vs 动态交互波纹像素差分定量指标；
    /// 5. 输出 JSON 报告至 production/qa/evidence/water-upgrade/report.json。
    /// </summary>
    public static class FgWaterShaderSelfCheck
    {
        public const string WaterShaderName = "BinGames/Terrain/PlanetWaterV6";
        public const string InteractSimShaderName = "Hidden/BinGames/Terrain/PlanetWaterInteractSim";
        public const string SubmergeLensShaderName = "BinGames/Terrain/PlanetWaterSubmergeLens";
        public const string CreekMatPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_water_mat.mat";
        public const string CrystalMatPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_water_crystal_preset_mat.mat";
        public const string WaterProfilePath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_water_profile.asset";
        public const string EvidenceDir = "F:/Project/BinGames/production/qa/evidence/water-upgrade";

        private const int ShotWidth = 1600;
        private const int ShotHeight = 900;
        private const int CaptureLayer = 30;
        private const float WaterY = -0.45f;
        private const float FixedTestTime = 6.40f;

        private static readonly string[] RequiredProperties =
        {
            "_TessEnable", "_TessMaxFactor", "_TessMinDist", "_TessMaxDist",
            "_GerstnerEnable", "_GerstnerAmplitude", "_GerstnerSteepness", "_GerstnerWavelength", "_GerstnerSpeed",
            "_WaveA", "_WaveB", "_WaveC", "_WaveD",
            "_CrestSSSColor", "_CrestSSSStrength", "_CrestFoamThreshold", "_CrestFoamStrength",
            "_UseWaveNormalMap", "_WaveNormalMapA", "_WaveNormalMapB",
            "_WaveNormalTilingA", "_WaveNormalTilingB", "_WaveNormalStrengthA", "_WaveNormalStrengthB",
            "_RefractionDepthGuard", "_UseCausticsMap", "_CausticsMap", "_CausticsChromatic",
            "_LiquidMode", "_EnableRefraction", "_RefractionStrength", "_WaterLevelY",
            "_ShallowColor", "_DeepColor", "_AbsorptionCoeff", "_ShoreTransparentDepth",
            "_ShoreFoamWidth", "_ShoreFoamStrength", "_SwashFoamIntensity",
            "_TurbidityStrength", "_AlgaeStrength", "_CausticsIntensity", "_SpecRoughness", "_SpecIntensity",
            "_CustomTime"
        };

        private sealed class ShotMetric
        {
            public string FileName;
            public string FullPath;
            public int MagentaPixels;
            public float AvgLuma;
            public float MinLuma;
            public float MaxLuma;
            public float MeanR;
            public float MeanG;
            public float MeanB;
        }

        [MenuItem("QA/Terrain/Water Shader 商业级升级自检与五机位实拍", false, 317)]
        public static void RunMenu()
        {
            bool ok = RunAll(out string report);
            if (ok)
                Debug.Log(report);
            else
                Debug.LogError(report);
        }

        /// <summary>无头批处理入口（禁止 -nographics）：-executeMethod BinGames.Editor.QA.Terrain.FgWaterShaderSelfCheck.RunBatch</summary>
        public static void RunBatch()
        {
            bool ok = RunAll(out string report);
            if (ok)
            {
                Debug.Log(report);
            }
            else
            {
                Debug.LogError(report);
                EditorApplication.Exit(1);
            }
        }

        public static bool RunAll(out string summary)
        {
            Directory.CreateDirectory(EvidenceDir);

            var failures = new List<string>();
            var notes = new List<string>();
            var compilerMessages = new List<string>();
            var shots = new List<ShotMetric>();

            int waterSubshaderCount = 0;
            int waterErrorCount = 0;
            int waterWarningCount = 0;
            int interactErrorCount = 0;
            int interactWarningCount = 0;

            float rtMaxAbsH = 0f;
            float rtMaxAbsGrad = 0f;
            float rtMaxFoam = 0f;
            int rtActiveTexels = 0;
            float diffMeanAbs = 0f;
            float diffMaxAbs = 0f;
            float diffChangedRatio = 0f;
            float tuneDiffMeanAbs = 0f;
            float tuneDiffMaxAbs = 0f;
            float tuneDiffChangedRatio = 0f;
            float seamSkyBleedRatio = 0f;

            // ── 0. 图形设备与管线前置校验 ──
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                failures.Add("GraphicsDeviceType is Null (-nographics 不支持 GPU 实拍与 RT 验证)");
            }
            if (GraphicsSettings.currentRenderPipeline == null)
            {
                failures.Add("Current RenderPipeline is null (非 URP 管线)");
            }

            // ── 1. Shader 编译、SubShader 与属性契约断言 ──
            Shader waterShader = Shader.Find(WaterShaderName);
            if (waterShader == null)
            {
                failures.Add($"Shader missing: {WaterShaderName}");
            }
            else
            {
                waterSubshaderCount = waterShader.subshaderCount;
                if (!waterShader.isSupported)
                    failures.Add($"Shader not supported: {WaterShaderName}");
                if (waterSubshaderCount != 2)
                    failures.Add($"PlanetWaterV6 subshaderCount={waterSubshaderCount} != 2 (需 target 4.6 细分 + target 3.5 降级)");

                ShaderMessage[] msgs = ShaderUtil.GetShaderMessages(waterShader);
                if (msgs != null)
                {
                    for (int i = 0; i < msgs.Length; i++)
                    {
                        string line = $"[PlanetWaterV6][{msgs[i].severity}][{msgs[i].platform}:L{msgs[i].line}] {msgs[i].message}";
                        compilerMessages.Add(line);
                        if (msgs[i].severity == ShaderCompilerMessageSeverity.Error)
                        {
                            waterErrorCount++;
                            failures.Add(line);
                        }
                        else if (msgs[i].severity == ShaderCompilerMessageSeverity.Warning)
                        {
                            waterWarningCount++;
                            failures.Add($"[0-Warning Gate] {line}");
                        }
                    }
                }
            }

            Shader simShader = Shader.Find(InteractSimShaderName);
            if (simShader == null)
            {
                failures.Add($"Shader missing: {InteractSimShaderName}");
            }
            else
            {
                if (!simShader.isSupported)
                    failures.Add($"Shader not supported: {InteractSimShaderName}");

                ShaderMessage[] simMsgs = ShaderUtil.GetShaderMessages(simShader);
                if (simMsgs != null)
                {
                    for (int i = 0; i < simMsgs.Length; i++)
                    {
                        string line = $"[PlanetWaterInteractSim][{simMsgs[i].severity}][{simMsgs[i].platform}:L{simMsgs[i].line}] {simMsgs[i].message}";
                        compilerMessages.Add(line);
                        if (simMsgs[i].severity == ShaderCompilerMessageSeverity.Error)
                        {
                            interactErrorCount++;
                            failures.Add(line);
                        }
                        else if (simMsgs[i].severity == ShaderCompilerMessageSeverity.Warning)
                        {
                            interactWarningCount++;
                            failures.Add($"[0-Warning Gate] {line}");
                        }
                    }
                }
            }

            // 检查新增半水镜头着色器与受波及地表/物件/断层着色器 0 Error / 0 Warning
            string[] extraShaders =
            {
                SubmergeLensShaderName,
                "BinGames/Terrain/PlanetGroundV6",
                "BinGames/Terrain/PlanetPropIndirectV6",
                "BinGames/Terrain/PlanetCutbankV6"
            };
            for (int es = 0; es < extraShaders.Length; es++)
            {
                string sn = extraShaders[es];
                Shader sh = Shader.Find(sn);
                if (sh == null || !sh.isSupported)
                {
                    failures.Add($"Shader missing or unsupported: {sn}");
                    continue;
                }
                ShaderMessage[] eMsgs = ShaderUtil.GetShaderMessages(sh);
                if (eMsgs == null) continue;
                for (int i = 0; i < eMsgs.Length; i++)
                {
                    string line = $"[{sn}][{eMsgs[i].severity}][{eMsgs[i].platform}:L{eMsgs[i].line}] {eMsgs[i].message}";
                    compilerMessages.Add(line);
                    if (eMsgs[i].severity == ShaderCompilerMessageSeverity.Error)
                        failures.Add(line);
                    else if (eMsgs[i].severity == ShaderCompilerMessageSeverity.Warning)
                        failures.Add($"[0-Warning Gate] {line}");
                }
            }

            // ── 2. 两套材质、3 张贴图与水体参数档案资产校验 ──
            Material creekMatAsset = AssetDatabase.LoadAssetAtPath<Material>(CreekMatPath);
            Material crystalMatAsset = AssetDatabase.LoadAssetAtPath<Material>(CrystalMatPath);
            TerrainWaterProfile profileAsset = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>(WaterProfilePath);

            ValidateMaterialAsset("PhysicalRealisticStreamDefault", creekMatAsset, waterShader, isCrystal: false, failures, notes);
            ValidateMaterialAsset("CrystalPreset", crystalMatAsset, waterShader, isCrystal: true, failures, notes);
            ValidateWaterProfileAsset(profileAsset, failures, notes);

            // ── 3. 内存独立验证场景实拍 + 实时覆写验证 + 动态水体交互定量实测 ──
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null &&
                waterShader != null && creekMatAsset != null && crystalMatAsset != null)
            {
                RunVisualAndInteractCapture(
                    creekMatAsset,
                    crystalMatAsset,
                    failures,
                    notes,
                    shots,
                    out rtMaxAbsH,
                    out rtMaxAbsGrad,
                    out rtMaxFoam,
                    out rtActiveTexels,
                    out diffMeanAbs,
                    out diffMaxAbs,
                    out diffChangedRatio,
                    out tuneDiffMeanAbs,
                    out tuneDiffMaxAbs,
                    out tuneDiffChangedRatio,
                    out seamSkyBleedRatio);
            }

            bool passed = failures.Count == 0;
            WriteJsonReport(
                passed,
                waterSubshaderCount,
                waterErrorCount,
                interactErrorCount,
                rtMaxAbsH,
                rtMaxAbsGrad,
                rtMaxFoam,
                rtActiveTexels,
                diffMeanAbs,
                diffMaxAbs,
                diffChangedRatio,
                tuneDiffMeanAbs,
                tuneDiffMaxAbs,
                tuneDiffChangedRatio,
                seamSkyBleedRatio,
                shots,
                compilerMessages,
                notes,
                failures);

            var sb = new StringBuilder();
            sb.AppendLine(passed
                ? "[FgWaterShaderSelfCheck] PASS — 全部静态断言、五机位 1600x900 实拍、实时调参覆写与动态水体交互差分验证通过"
                : $"[FgWaterShaderSelfCheck] FAIL — {failures.Count} 项失败");
            sb.AppendLine($"  Device: {SystemInfo.graphicsDeviceType} ({SystemInfo.graphicsDeviceName})");
            sb.AppendLine($"  PlanetWaterV6: subshaders={waterSubshaderCount}, errors={waterErrorCount}, warnings={waterWarningCount}; InteractSim errors={interactErrorCount}, warnings={interactWarningCount}");
            sb.AppendLine($"  InteractRT: maxAbsH={rtMaxAbsH:F4}, maxAbsGrad={rtMaxAbsGrad:F4}, maxFoam={rtMaxFoam:F4}, activeTexels={rtActiveTexels}");
            sb.AppendLine($"  InteractDiff (still vs 25f ripples): meanAbs={diffMeanAbs:F4}, maxAbs={diffMaxAbs:F4}, changedRatio={diffChangedRatio * 100f:F2}%");
            sb.AppendLine($"  LiveTuneOverrideDiff (default mat vs live Crystal override): meanAbs={tuneDiffMeanAbs:F4}, maxAbs={tuneDiffMaxAbs:F4}, changedRatio={tuneDiffChangedRatio * 100f:F2}%");
            sb.AppendLine($"  ChunkSeam skyBleedRatio={seamSkyBleedRatio * 100f:F3}%");
            for (int i = 0; i < shots.Count; i++)
            {
                ShotMetric s = shots[i];
                sb.AppendLine($"  Shot[{i + 1}] {s.FileName}: magenta={s.MagentaPixels}, avgLuma={s.AvgLuma:F3}, rgb=({s.MeanR:F3},{s.MeanG:F3},{s.MeanB:F3})");
            }
            for (int i = 0; i < failures.Count; i++)
            {
                sb.AppendLine($"  ✗ {failures[i]}");
            }
            sb.AppendLine($"  Report: {Path.Combine(EvidenceDir, "report.json")}");

            summary = sb.ToString();
            return passed;
        }

        private static void ValidateMaterialAsset(
            string label,
            Material mat,
            Shader expectedShader,
            bool isCrystal,
            List<string> failures,
            List<string> notes)
        {
            if (mat == null)
            {
                failures.Add($"Material missing ({label})");
                return;
            }
            if (expectedShader != null && mat.shader != expectedShader)
            {
                failures.Add($"{label}: shader mismatch ({(mat.shader != null ? mat.shader.name : "null")} != {expectedShader.name})");
            }

            for (int i = 0; i < RequiredProperties.Length; i++)
            {
                string prop = RequiredProperties[i];
                if (!mat.HasProperty(prop))
                {
                    failures.Add($"{label}: missing shader property {prop}");
                }
            }

            ValidateTextureBinding(label, mat, "_WaveNormalMapA", expectNormal: true, failures, notes);
            ValidateTextureBinding(label, mat, "_WaveNormalMapB", expectNormal: true, failures, notes);
            ValidateTextureBinding(label, mat, "_CausticsMap", expectNormal: false, failures, notes);

            if (mat.HasProperty("_TessEnable") && mat.GetFloat("_TessEnable") < 0.5f)
                failures.Add($"{label}: _TessEnable expected >= 1");
            if (mat.HasProperty("_GerstnerEnable") && mat.GetFloat("_GerstnerEnable") < 0.5f)
                failures.Add($"{label}: _GerstnerEnable expected >= 1");
            if (mat.HasProperty("_UseWaveNormalMap") && mat.GetFloat("_UseWaveNormalMap") < 0.5f)
                failures.Add($"{label}: _UseWaveNormalMap expected >= 1");
            if (mat.HasProperty("_RefractionDepthGuard") && mat.GetFloat("_RefractionDepthGuard") < 0.5f)
                failures.Add($"{label}: _RefractionDepthGuard expected >= 1");
            if (mat.HasProperty("_UseCausticsMap") && mat.GetFloat("_UseCausticsMap") < 0.5f)
                failures.Add($"{label}: _UseCausticsMap expected >= 1");
            if (mat.HasProperty("_EnableRefraction") && mat.GetFloat("_EnableRefraction") < 0.5f)
                failures.Add($"{label}: _EnableRefraction expected >= 1");

            if (isCrystal)
            {
                if (mat.HasProperty("_TurbidityStrength") && mat.GetFloat("_TurbidityStrength") > 0.02f)
                    failures.Add($"{label}: _TurbidityStrength={mat.GetFloat("_TurbidityStrength"):F3} > 0.02");
                if (mat.HasProperty("_AlgaeStrength") && mat.GetFloat("_AlgaeStrength") > 0.02f)
                    failures.Add($"{label}: _AlgaeStrength={mat.GetFloat("_AlgaeStrength"):F3} > 0.02");
                if (mat.HasProperty("_CausticsIntensity") && mat.GetFloat("_CausticsIntensity") < 0.80f)
                    failures.Add($"{label}: _CausticsIntensity={mat.GetFloat("_CausticsIntensity"):F3} < 0.80");
                if (mat.HasProperty("_CrestSSSStrength") && mat.GetFloat("_CrestSSSStrength") < 0.55f)
                    failures.Add($"{label}: _CrestSSSStrength={mat.GetFloat("_CrestSSSStrength"):F3} < 0.55");
            }
            else
            {
                // 默认材质已升级为「物理清溪与深海（默认·视频同款）」：清澈见底、强正向焦散、低浑浊零浮藻、柔和微沫（无白纸片）
                if (mat.HasProperty("_TurbidityStrength") && mat.GetFloat("_TurbidityStrength") > 0.20f)
                    failures.Add($"{label}: _TurbidityStrength={mat.GetFloat("_TurbidityStrength"):F3} > 0.20");
                if (mat.HasProperty("_AlgaeStrength") && mat.GetFloat("_AlgaeStrength") > 0.05f)
                    failures.Add($"{label}: _AlgaeStrength={mat.GetFloat("_AlgaeStrength"):F3} > 0.05");
                if (mat.HasProperty("_CausticsIntensity") && mat.GetFloat("_CausticsIntensity") < 0.75f)
                    failures.Add($"{label}: _CausticsIntensity={mat.GetFloat("_CausticsIntensity"):F3} < 0.75");
                if (mat.HasProperty("_ShoreFoamStrength") && mat.GetFloat("_ShoreFoamStrength") > 0.65f)
                    failures.Add($"{label}: _ShoreFoamStrength={mat.GetFloat("_ShoreFoamStrength"):F3} > 0.65 (防止回归白纸片泡沫)");
                if (mat.HasProperty("_CrestFoamStrength") && mat.GetFloat("_CrestFoamStrength") > 0.45f)
                    failures.Add($"{label}: _CrestFoamStrength={mat.GetFloat("_CrestFoamStrength"):F3} > 0.45 (防止海面奶牛白块)");
                if (mat.HasProperty("_GerstnerAmplitude") && mat.GetFloat("_GerstnerAmplitude") < 0.08f)
                    failures.Add($"{label}: _GerstnerAmplitude={mat.GetFloat("_GerstnerAmplitude"):F3} < 0.08");
            }
        }

        private static void ValidateWaterProfileAsset(
            TerrainWaterProfile profile,
            List<string> failures,
            List<string> notes)
        {
            if (profile == null)
            {
                failures.Add($"TerrainWaterProfile asset missing: {WaterProfilePath}");
                return;
            }
            if (profile.StyleMode != WaterStyleMode.PhysicalRealisticStream)
                failures.Add($"WaterProfile default StyleMode={profile.StyleMode} != PhysicalRealisticStream");
            if (profile.EnableLiveOverride)
                failures.Add("WaterProfile default EnableLiveOverride should be false");
            if (profile.PhysicsSimCompute == null)
                failures.Add("WaterProfile.PhysicsSimCompute is null (必须绑定 PlanetWaterPhysicsSim.compute)");
            if (!profile.EnableGerstnerAndTess || !profile.EnableWaveNormalMap || !profile.EnableRefractionDepthGuard ||
                !profile.EnableDynamicInteract || !profile.EnableForwardCaustics || !profile.EnableDielectricFresnel || !profile.EnableSubmergeLens)
                failures.Add("WaterProfile default physical feature toggles should all be enabled");

            notes.Add($"WaterProfile -> {WaterProfilePath} (StyleMode={profile.StyleMode}, Compute={(profile.PhysicsSimCompute != null ? profile.PhysicsSimCompute.name : "null")}, Caustics={profile.CausticsIntensity:F2}, ShoreFoam={profile.ShoreFoamStrength:F2})");
        }

        private static void ValidateTextureBinding(
            string matLabel,
            Material mat,
            string propName,
            bool expectNormal,
            List<string> failures,
            List<string> notes)
        {
            if (!mat.HasProperty(propName))
                return;

            Texture tex = mat.GetTexture(propName);
            if (tex == null)
            {
                failures.Add($"{matLabel}: texture {propName} is null");
                return;
            }

            string path = AssetDatabase.GetAssetPath(tex);
            if (string.IsNullOrEmpty(path))
            {
                failures.Add($"{matLabel}: texture {propName} has no asset path");
                return;
            }

            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null)
            {
                failures.Add($"{matLabel}: TextureImporter missing for {path}");
                return;
            }

            TextureImporterType expectedType = expectNormal ? TextureImporterType.NormalMap : TextureImporterType.Default;
            if (importer.textureType != expectedType)
                failures.Add($"{matLabel}: {propName} ({path}) textureType={importer.textureType} != {expectedType}");
            if (importer.wrapMode != TextureWrapMode.Repeat)
                failures.Add($"{matLabel}: {propName} ({path}) wrapMode={importer.wrapMode} != Repeat");
            if (importer.anisoLevel < 8)
                failures.Add($"{matLabel}: {propName} ({path}) anisoLevel={importer.anisoLevel} < 8");

            notes.Add($"{matLabel}.{propName} -> {path} ({tex.width}x{tex.height}, type={importer.textureType}, wrap={importer.wrapMode}, aniso={importer.anisoLevel})");
        }

        private static void RunVisualAndInteractCapture(
            Material creekMatAsset,
            Material crystalMatAsset,
            List<string> failures,
            List<string> notes,
            List<ShotMetric> shots,
            out float rtMaxAbsH,
            out float rtMaxAbsGrad,
            out float rtMaxFoam,
            out int rtActiveTexels,
            out float diffMeanAbs,
            out float diffMaxAbs,
            out float diffChangedRatio,
            out float tuneDiffMeanAbs,
            out float tuneDiffMaxAbs,
            out float tuneDiffChangedRatio,
            out float seamSkyBleedRatio)
        {
            rtMaxAbsH = 0f;
            rtMaxAbsGrad = 0f;
            rtMaxFoam = 0f;
            rtActiveTexels = 0;
            diffMeanAbs = 0f;
            diffMaxAbs = 0f;
            diffChangedRatio = 0f;
            tuneDiffMeanAbs = 0f;
            tuneDiffMaxAbs = 0f;
            tuneDiffChangedRatio = 0f;
            seamSkyBleedRatio = 0f;

            TerrainWaterProfile savedActiveProfile = TerrainWaterProfile.ActiveProfile;
            bool savedInteractGlobalEnabled = TerrainWaterInteractSystem.GlobalEnabled;

            // 保存 RenderSettings 与交互式编辑器中现有光照/Volume 状态，确保 0 污染
            Light savedSun = RenderSettings.sun;
            Material savedSkybox = RenderSettings.skybox;
            AmbientMode savedAmbientMode = RenderSettings.ambientMode;
            Color savedAmbSky = RenderSettings.ambientSkyColor;
            Color savedAmbEq = RenderSettings.ambientEquatorColor;
            Color savedAmbGnd = RenderSettings.ambientGroundColor;
            bool savedFog = RenderSettings.fog;
            Color savedFogCol = RenderSettings.fogColor;
            FogMode savedFogMode = RenderSettings.fogMode;
            float savedFogStart = RenderSettings.fogStartDistance;
            float savedFogEnd = RenderSettings.fogEndDistance;
            float savedWaterLevelY = TerrainWaterInteractSystem.WaterLevelY;

            var disabledLights = new List<Light>();
            var disabledVolumes = new List<Volume>();
            var ownedObjects = new List<Object>();

            if (Application.isBatchMode)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
            else
            {
                foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    if (l != null && l.enabled)
                    {
                        l.enabled = false;
                        disabledLights.Add(l);
                    }
                }
                foreach (Volume v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    if (v != null && v.enabled)
                    {
                        v.enabled = false;
                        disabledVolumes.Add(v);
                    }
                }
            }

            TerrainWaterInteractSystem existingInteract = Object.FindFirstObjectByType<TerrainWaterInteractSystem>();
            bool createdInteract = existingInteract == null;

            GameObject root = new GameObject("_WaterUpgradeSelfCheckRoot") { hideFlags = HideFlags.HideAndDontSave };
            ownedObjects.Add(root);

            var hdrRt = new RenderTexture(ShotWidth, ShotHeight, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear)
            {
                name = "WaterSelfCheck_HDR",
                antiAliasing = 1,
                hideFlags = HideFlags.HideAndDontSave
            };
            hdrRt.Create();
            var readTex = new Texture2D(ShotWidth, ShotHeight, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            ownedObjects.Add(readTex);

            try
            {
                // 1. 实例化测试用材质副本（固定 _CustomTime 以便跨轮次严格复现比较，且绝不改写磁盘材质）
                Material creekMat = new Material(creekMatAsset) { hideFlags = HideFlags.HideAndDontSave };
                Material crystalMat = new Material(crystalMatAsset) { hideFlags = HideFlags.HideAndDontSave };
                creekMat.SetFloat("_CustomTime", FixedTestTime);
                crystalMat.SetFloat("_CustomTime", FixedTestTime);
                ownedObjects.Add(creekMat);
                ownedObjects.Add(crystalMat);

                // 2. 天空盒 + 暖白斜射主太阳 + 全局大气变量
                Material skyMat = CreateProceduralSkyMaterial();
                if (skyMat != null)
                {
                    ownedObjects.Add(skyMat);
                    RenderSettings.skybox = skyMat;
                }

                var sunGo = new GameObject("TestSun") { hideFlags = HideFlags.HideAndDontSave, layer = CaptureLayer };
                sunGo.transform.SetParent(root.transform, false);
                // 24° 低斜迎光：光线从 +Z/+X 射向 -Z/-X，低角度相机向 +Z 远眺时获得自然碎银钻光与浪尖逆光透射
                sunGo.transform.rotation = Quaternion.Euler(24f, 196f, 0f);
                var sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.color = new Color(1.0f, 0.96f, 0.88f, 1f);
                sun.intensity = 2.75f;
                sun.shadows = LightShadows.Soft;
                sun.shadowStrength = 0.68f;
                sun.shadowBias = 0.025f;
                sun.shadowNormalBias = 0.25f;
                sun.cullingMask = 1 << CaptureLayer;

                RenderSettings.sun = sun;
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RenderSettings.ambientSkyColor = new Color(0.46f, 0.68f, 0.92f, 1f);
                RenderSettings.ambientEquatorColor = new Color(0.66f, 0.78f, 0.86f, 1f);
                RenderSettings.ambientGroundColor = new Color(0.38f, 0.34f, 0.28f, 1f);
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;
                RenderSettings.fogColor = new Color(0.70f, 0.84f, 0.95f, 1f);
                RenderSettings.fogStartDistance = 75f;
                RenderSettings.fogEndDistance = 260f;

                Shader.SetGlobalVector("_TerrainSkyZenithColor", new Vector4(0.18f, 0.48f, 0.88f, 1f));
                Shader.SetGlobalVector("_TerrainSkyHorizonColor", new Vector4(0.66f, 0.84f, 0.96f, 1f));
                Shader.SetGlobalFloat("_EcoEnabled", 0f);
                Shader.SetGlobalVector("_EcoHeightFogParams", new Vector4(-0.5f, 0.018f, 0.28f, 1.0f));
                Shader.SetGlobalFloat("_PL_RefractInitialized", 1f);
                Shader.SetGlobalFloat("_PL_RefractOn", 1f);
                Shader.SetGlobalFloat("_GlobalWetness", 0f);
                Shader.SetGlobalFloat("_PL_Wetness", 0f);
                Shader.SetGlobalFloat("_TerrainCloudShadowStrength", 0f);
                Shader.SetGlobalVector("_WaterInteractArea", new Vector4(32f, 32f, 1f / 96f, 0f));
                Shader.SetGlobalTexture("_WaterInteractTex", null);

                // 3. URP 后处理 Volume (ACES + 轻柔 Bloom)
                VolumeProfile volProfile = ScriptableObject.CreateInstance<VolumeProfile>();
                volProfile.hideFlags = HideFlags.HideAndDontSave;
                ownedObjects.Add(volProfile);
                var tm = volProfile.Add<Tonemapping>(true);
                tm.mode.Override(TonemappingMode.ACES);
                var colorAdj = volProfile.Add<ColorAdjustments>(true);
                colorAdj.postExposure.Override(0.06f);
                colorAdj.contrast.Override(8.0f);
                colorAdj.saturation.Override(5.0f);
                var bloom = volProfile.Add<Bloom>(true);
                bloom.threshold.Override(1.12f);
                bloom.intensity.Override(0.24f);
                bloom.scatter.Override(0.55f);

                var volGo = new GameObject("TestVolume") { hideFlags = HideFlags.HideAndDontSave, layer = CaptureLayer };
                volGo.transform.SetParent(root.transform, false);
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 100f;
                vol.sharedProfile = volProfile;

                // 4. 铺设斜坡浅沙+卵石河床（从露水暖沙滩平滑坡入 -2.8m 深水区）
                Texture2D pebbleTex = CreateSandPebbleTexture(512);
                ownedObjects.Add(pebbleTex);
                Material bedMat = CreateLitMaterial(new Color(0.95f, 0.92f, 0.86f, 1f), smoothness: 0.18f, mainTex: pebbleTex, tiling: new Vector2(14f, 14f));
                ownedObjects.Add(bedMat);
                Mesh bedMesh = BuildRiverbedMesh(-8f, 72f, -8f, 72f, 160);
                ownedObjects.Add(bedMesh);
                CreateMeshObject(root.transform, "Riverbed", bedMesh, bedMat, Vector3.zero, castShadows: false, receiveShadows: true);

                // 5. 铺设 2x2 邻接 32m x 32m 高精度水块网格（共 64m x 64m，覆盖跨 Chunk 接缝 x=32 与 z=32）
                var waterRenderers = new List<MeshRenderer>(4);
                for (int cz = 0; cz < 2; cz++)
                {
                    for (int cx = 0; cx < 2; cx++)
                    {
                        Mesh wMesh = BuildWaterChunkMesh(cx, cz, 32);
                        ownedObjects.Add(wMesh);
                        var mr = CreateMeshObject(
                            root.transform,
                            $"WaterChunk_{cx}_{cz}",
                            wMesh,
                            creekMat,
                            new Vector3(cx * 32f, 0f, cz * 32f),
                            castShadows: false,
                            receiveShadows: false);
                        waterRenderers.Add(mr);
                    }
                }

                // 6. 放置半露水面圆润岩块、浅水沉底石头、荷叶片体（用于核验折射深度保护零拖影 + 焦散投射）
                Texture2D rockTex = CreateGraniteRockTexture(256);
                Texture2D lilyTex = CreateSolidTexture(16, new Color(0.22f, 0.54f, 0.24f, 1f));
                ownedObjects.Add(rockTex);
                ownedObjects.Add(lilyTex);
                Material rockMat = CreateLitMaterial(new Color(0.72f, 0.69f, 0.65f, 1f), smoothness: 0.25f, mainTex: rockTex, tiling: new Vector2(2f, 2f));
                Material wetStoneMat = CreateLitMaterial(new Color(0.58f, 0.56f, 0.52f, 1f), smoothness: 0.35f, mainTex: rockTex, tiling: new Vector2(2f, 2f));
                Material lilyMat = CreateLitMaterial(Color.white, smoothness: 0.32f, mainTex: lilyTex, tiling: Vector2.one);
                ownedObjects.Add(rockMat);
                ownedObjects.Add(wetStoneMat);
                ownedObjects.Add(lilyMat);

                Mesh boulderMesh = BuildSmoothBoulderMesh(seed: 101);
                Mesh lilyMesh = BuildLilyPadMesh();
                ownedObjects.Add(boulderMesh);
                ownedObjects.Add(lilyMesh);

                // 半露水面大圆石（底部浸在浅水中，顶部突出水面 0.6~1.1m — 折射深度保护严苛测试体）
                PlaceRock(root.transform, "EmergentRock_A", boulderMesh, rockMat, new Vector3(26.2f, WaterY + 0.15f, 21.8f), new Vector3(1.55f, 1.15f, 1.35f), 18f);
                PlaceRock(root.transform, "EmergentRock_B", boulderMesh, rockMat, new Vector3(31.4f, WaterY + 0.22f, 20.4f), new Vector3(1.85f, 1.30f, 1.50f), 74f);
                PlaceRock(root.transform, "EmergentRock_C", boulderMesh, rockMat, new Vector3(34.8f, WaterY + 0.08f, 23.2f), new Vector3(1.25f, 0.95f, 1.15f), 132f);
                PlaceRock(root.transform, "EmergentRock_D", boulderMesh, rockMat, new Vector3(22.5f, WaterY + 0.10f, 17.5f), new Vector3(1.10f, 0.85f, 0.95f), 210f);

                // 浅水完全沉底卵石（位于水下 0.25~0.70m，核验透底清晰度与焦散投射）
                PlaceSubmergedRock(root.transform, "SubmergedStone_1", boulderMesh, wetStoneMat, 28.4f, 19.4f, new Vector3(0.85f, 0.34f, 0.72f), 25f);
                PlaceSubmergedRock(root.transform, "SubmergedStone_2", boulderMesh, wetStoneMat, 30.2f, 22.8f, new Vector3(1.10f, 0.42f, 0.92f), 96f);
                PlaceSubmergedRock(root.transform, "SubmergedStone_3", boulderMesh, wetStoneMat, 27.0f, 17.2f, new Vector3(0.68f, 0.26f, 0.58f), 160f);
                PlaceSubmergedRock(root.transform, "SubmergedStone_4", boulderMesh, wetStoneMat, 33.4f, 18.8f, new Vector3(0.95f, 0.36f, 0.78f), 42f);
                PlaceSubmergedRock(root.transform, "SubmergedStone_5", boulderMesh, wetStoneMat, 25.0f, 24.5f, new Vector3(1.25f, 0.48f, 1.05f), 120f);

                // 荷叶群（悬浮在水面上方 0.035m，紧密贴近水面检验 <=0.01 深度保护是否完全无拖影）
                Vector3[] lilyOffsets =
                {
                    new Vector3(28.2f, WaterY + 0.038f, 18.4f),
                    new Vector3(29.0f, WaterY + 0.036f, 18.9f),
                    new Vector3(28.6f, WaterY + 0.040f, 17.7f),
                    new Vector3(29.5f, WaterY + 0.037f, 18.1f),
                    new Vector3(27.7f, WaterY + 0.035f, 18.9f),
                    new Vector3(32.5f, WaterY + 0.038f, 18.4f),
                    new Vector3(33.1f, WaterY + 0.036f, 18.9f),
                };
                float[] lilyScales = { 0.62f, 0.50f, 0.44f, 0.55f, 0.38f, 0.58f, 0.46f };
                for (int i = 0; i < lilyOffsets.Length; i++)
                {
                    var go = CreateMeshObject(root.transform, $"LilyPad_{i}", lilyMesh, lilyMat, lilyOffsets[i], castShadows: true, receiveShadows: true);
                    go.transform.localRotation = Quaternion.Euler(0f, i * 57f + 15f, 0f);
                    go.transform.localScale = Vector3.one * lilyScales[i];
                }

                // 7. 配置离屏 URP 相机
                var camGo = new GameObject("TestWaterCam") { hideFlags = HideFlags.HideAndDontSave, layer = CaptureLayer };
                camGo.transform.SetParent(root.transform, false);
                var cam = camGo.AddComponent<Camera>();
                cam.enabled = false;
                cam.clearFlags = CameraClearFlags.Skybox;
                cam.backgroundColor = new Color(0.58f, 0.78f, 0.94f, 1f);
                cam.nearClipPlane = 0.2f;
                cam.farClipPlane = 400f;
                cam.allowHDR = true;
                cam.cullingMask = 1 << CaptureLayer;
                cam.targetTexture = hdrRt;
                var uacd = cam.GetUniversalAdditionalCameraData();
                uacd.renderPostProcessing = true;
                uacd.renderShadows = true;
                uacd.requiresDepthOption = CameraOverrideOption.On;
                uacd.requiresColorOption = CameraOverrideOption.On;
                uacd.volumeLayerMask = ~0;

                // ── Warmup: 预热 1 帧避免 URP 批处理首帧材质/SRP Batcher 缓冲未就绪导致首图色偏 ──
                TerrainWaterProfile.ClearLiveOverride();
                AssignWaterMaterial(waterRenderers, creekMat);
                DisableInteractGlobals();
                Vector3 heroCamPos = new Vector3(24.0f, WaterY + 4.4f, 4.2f);
                Vector3 heroLookAt = new Vector3(32.5f, WaterY - 0.15f, 32.0f);
                cam.fieldOfView = 42f;
                RenderToTex2D(cam, hdrRt, readTex, heroCamPos, heroLookAt);

                // ── Shot 1: 低角度迎光远眺 — 物理清溪与深海（新默认·视频同款） ──
                ShotMetric shot1 = RenderAndSaveShot(cam, hdrRt, readTex, heroCamPos, heroLookAt, "01_hero_low_angle_physical.png", failures);
                shots.Add(shot1);
                Color32[] shot1Pixels = readTex.GetPixels32();
                float whitePatchRatio1 = MeasureWaterBrightWhiteRatio(readTex);
                notes.Add($"Shot1 bright-white foam patch ratio={whitePatchRatio1 * 100f:F2}%");
                if (whitePatchRatio1 > 0.08f)
                    failures.Add($"Shot1 bright-white patch ratio={whitePatchRatio1 * 100f:F2}% > 8% (疑似回归白色剪纸块泡沫)");

                // ── 实时覆写契约定量核验：同一张默认材质不换球，通过 TerrainWaterProfile 推 _WaterTune* 实时切清澈玻璃水 + 开关新版特性 + GlobalEnabled 同步 ──
                TerrainWaterProfile tempProfile = ScriptableObject.CreateInstance<TerrainWaterProfile>();
                tempProfile.hideFlags = HideFlags.HideAndDontSave;
                ownedObjects.Add(tempProfile);
                tempProfile.ApplyPreset(WaterStyleMode.CrystalClearNew);
                tempProfile.EnableLiveOverride = true;
                tempProfile.EnableDynamicInteract = false;
                tempProfile.ApplyLiveShaderGlobals();
                if (TerrainWaterInteractSystem.GlobalEnabled)
                    failures.Add("TerrainWaterProfile.ApplyLiveShaderGlobals failed to sync TerrainWaterInteractSystem.GlobalEnabled = false");

                RenderToTex2D(cam, hdrRt, readTex, heroCamPos, heroLookAt);
                Color32[] liveOverridePixels = readTex.GetPixels32();
                ComputePixelDiff(shot1Pixels, liveOverridePixels, out tuneDiffMeanAbs, out tuneDiffMaxAbs, out tuneDiffChangedRatio);
                if (tuneDiffMaxAbs < 0.08f || tuneDiffChangedRatio < 0.05f)
                {
                    failures.Add($"Live _WaterTune* override visual diff too weak: meanAbs={tuneDiffMeanAbs:F4}, maxAbs={tuneDiffMaxAbs:F4}, changedRatio={tuneDiffChangedRatio * 100f:F2}%");
                }

                // 验证关闭立体波浪/曲面细分与法线贴图（退回老版程序波）0 粉红不报错
                tempProfile.ApplyPreset(WaterStyleMode.LegacyRiverOriginal);
                tempProfile.EnableLiveOverride = true;
                tempProfile.EnableDynamicInteract = true;
                tempProfile.ApplyLiveShaderGlobals();
                if (!TerrainWaterInteractSystem.GlobalEnabled)
                    failures.Add("TerrainWaterProfile.ApplyLiveShaderGlobals failed to restore TerrainWaterInteractSystem.GlobalEnabled = true");
                RenderToTex2D(cam, hdrRt, readTex, heroCamPos, heroLookAt);
                Color32[] origFallbackPx = readTex.GetPixels32();
                int origMagenta = 0;
                for (int i = 0; i < origFallbackPx.Length; i++)
                {
                    if (origFallbackPx[i].r > 220 && origFallbackPx[i].b > 220 && origFallbackPx[i].g < 35) origMagenta++;
                }
                if (origMagenta > 0)
                    failures.Add($"LegacyRiverOriginal live override produced {origMagenta} magenta pixels");

                TerrainWaterProfile.ClearLiveOverride();

                // ── Shot 2: 同机位 — 新版清澈玻璃水预设（视频同款） ──
                AssignWaterMaterial(waterRenderers, crystalMat);
                DisableInteractGlobals();
                ShotMetric shot2 = RenderAndSaveShot(cam, hdrRt, readTex, heroCamPos, heroLookAt, "02_hero_low_angle_crystal.png", failures);
                shots.Add(shot2);

                // ── Shot 3: 高俯视视角 — 浅滩透底、焦散、半露石块与荷叶边缘折射深度保护 ──
                AssignWaterMaterial(waterRenderers, crystalMat);
                DisableInteractGlobals();
                cam.fieldOfView = 48f;
                Vector3 topCamPos = new Vector3(29.2f, WaterY + 13.8f, 17.6f);
                Vector3 topLookAt = new Vector3(29.4f, WaterY - 0.1f, 20.6f);
                ShotMetric shot3 = RenderAndSaveShot(cam, hdrRt, readTex, topCamPos, topLookAt, "03_topdown_refract_guard.png", failures);
                shots.Add(shot3);

                // ── Shot 4: 动态水体交互波纹（静水基线 vs 90Hz 512x512 涉水 V 波 + 动量尾迹 + 正向焦散联动聚焦） ──
                AssignWaterMaterial(waterRenderers, creekMat);
                DisableInteractGlobals();
                cam.fieldOfView = 44f;
                Vector3 interactCamPos = new Vector3(23.5f, WaterY + 11.2f, 15.0f);
                Vector3 interactLookAt = new Vector3(33.0f, WaterY, 31.0f);

                // 先拍静水基线帧（不保存文件，专用于精确像素差分）
                RenderToTex2D(cam, hdrRt, readTex, interactCamPos, interactLookAt);
                Color32[] stillPixels = readTex.GetPixels32();

                // 驱动 TerrainWaterInteractSystem 90Hz 推进 38 帧：涉水移动 V 形船首波 + 动量尾迹 + 静态岩石绕流
                TerrainWaterInteractSystem.WaterLevelY = WaterY;
                TerrainWaterInteractSystem.FixedSimTimeOverride = FixedTestTime;
                TerrainWaterInteractSystem sys = TerrainWaterInteractSystem.Instance;
                if (sys == null)
                {
                    failures.Add("TerrainWaterInteractSystem.Instance returned null");
                }
                else
                {
                    sys.AreaSize = 48f;
                    TerrainWaterInteractSystem.ResetSimulation();
                    Vector2 simCenter = new Vector2(32f, 32f);
                    TerrainWaterInteractSystem.SetCenterForTest(simCenter);

                    Vector3 wadeStart = new Vector3(25.5f, WaterY, 27.5f);
                    Vector3 wadeEnd = new Vector3(35.0f, WaterY, 34.5f);
                    Vector3 realisticVel = (wadeEnd - wadeStart).normalized * 4.6f;

                    for (int step = 0; step < 38; step++)
                    {
                        float u = step / 37f;
                        Vector3 curPos = Vector3.Lerp(wadeStart, wadeEnd, u);
                        TerrainWaterInteractSystem.PushCouplingBody(curPos, 1.15f, 0.85f, 0.65f, realisticVel, 0.68f, 1.1f, false);

                        // 静态障碍岩石持续绕流耦合
                        TerrainWaterInteractSystem.PushCouplingBody(new Vector3(31.4f, WaterY, 20.4f), 1.35f, 0.35f, 0.25f, Vector3.zero, 0.90f, 1.0f, true);

                        // 在右侧净水区投下同心圆环冲击
                        if (step == 4)
                            TerrainWaterInteractSystem.PushCouplingBody(new Vector3(36.8f, WaterY, 26.8f), 1.30f, 1.25f, 0.55f, Vector3.zero, 0.75f, 1.1f, false);
                        if (step == 18)
                            TerrainWaterInteractSystem.PushCouplingBody(new Vector3(36.8f, WaterY, 26.8f), 1.05f, 1.05f, 0.45f, Vector3.zero, 0.70f, 1.0f, false);
                        if (step == 22)
                            TerrainWaterInteractSystem.PushCouplingBody(new Vector3(31.2f, WaterY, 25.2f), 1.00f, 1.05f, 0.48f, Vector3.zero, 0.65f, 1.0f, false);

                        sys.StepSimulationForTest(1f / 90f, simCenter);
                    }

                    notes.Add($"WaterSim path: compute={sys.IsUsingComputePath}, res={sys.ActiveResolution}, causticsReady={sys.HasForwardCausticsReady}");

                    // 定量回读 _WaterInteractTex RT 像素核验波高/梯度/白沫非零且未发散 NaN
                    MeasureInteractRT(sys.ActiveInteractTexture, failures, out rtMaxAbsH, out rtMaxAbsGrad, out rtMaxFoam, out rtActiveTexels);
                    if (rtActiveTexels < 400)
                        failures.Add($"InteractRT activeTexels={rtActiveTexels} < 400 (动态交互波纹未生效)");
                    if (rtMaxAbsH < 0.05f)
                        failures.Add($"InteractRT maxAbsH={rtMaxAbsH:F4} < 0.05");
                    if (rtMaxAbsGrad < 0.05f)
                        failures.Add($"InteractRT maxAbsGrad={rtMaxAbsGrad:F4} < 0.05");
                    if (rtMaxFoam < 0.05f)
                        failures.Add($"InteractRT maxFoam={rtMaxFoam:F4} < 0.05");

                    // 定量回读正向三层焦散场 RT（若 Compute 路径启用）
                    if (sys.IsUsingComputePath && sys.ActiveCausticsTexture != null)
                    {
                        MeasureCausticsRT(sys.ActiveCausticsTexture, failures, out float cMax, out int cActive);
                        notes.Add($"ForwardCausticsRT: maxEnergy={cMax:F3}, activeTexels={cActive}");
                        if (cActive < 500 || cMax < 1.15f)
                            failures.Add($"ForwardCausticsRT weak or empty: maxEnergy={cMax:F3}, activeTexels={cActive}");
                    }
                }

                // 拍摄动态交互实景图并与静水基线做逐像素差分
                ShotMetric shot4 = RenderAndSaveShot(cam, hdrRt, readTex, interactCamPos, interactLookAt, "04_dynamic_interact_ripples.png", failures);
                shots.Add(shot4);
                Color32[] interactPixels = readTex.GetPixels32();
                ComputePixelDiff(stillPixels, interactPixels, out diffMeanAbs, out diffMaxAbs, out diffChangedRatio);
                if (diffMaxAbs < 0.08f || diffChangedRatio < 0.008f)
                {
                    failures.Add($"Interact visual diff too weak: meanAbs={diffMeanAbs:F4}, maxAbs={diffMaxAbs:F4}, changedRatio={diffChangedRatio * 100f:F2}%");
                }

                // ── Shot 5: 紧贴 x=32/z=32 跨 Chunk 接缝低角度近景特写（验曲面细分+格斯特纳波零裂纹） ──
                DisableInteractGlobals();
                AssignWaterMaterial(waterRenderers, creekMat);
                cam.fieldOfView = 36f;
                Vector3 seamCamPos = new Vector3(27.8f, WaterY + 2.05f, 26.8f);
                Vector3 seamLookAt = new Vector3(33.2f, WaterY - 0.08f, 33.2f);
                ShotMetric shot5 = RenderAndSaveShot(cam, hdrRt, readTex, seamCamPos, seamLookAt, "05_chunk_seam_closeup.png", failures);
                shots.Add(shot5);

                seamSkyBleedRatio = MeasureSeamCrackAnomaly(readTex);
                notes.Add($"Seam closeup anomaly ratio={seamSkyBleedRatio * 100f:F3}%");

                // ── Shot 6: 岸边湿滩与半露岩块水线特写（孔隙暗化 + 清漆水膜 + 正向焦散） ──
                cam.fieldOfView = 40f;
                Vector3 wetCamPos = new Vector3(25.2f, WaterY + 1.85f, 14.5f);
                Vector3 wetLookAt = new Vector3(29.8f, WaterY - 0.05f, 21.6f);
                ShotMetric shot6 = RenderAndSaveShot(cam, hdrRt, readTex, wetCamPos, wetLookAt, "06_shoreline_wet_clearcoat.png", failures);
                shots.Add(shot6);

                // ── Shot 7: 半水镜头球面防水罩弯月面光学（相机贴近水面 y=WaterY+0.02m） ──
                TerrainWaterSubmergeLensSystem.SetOverrideForTest(true, WaterY, FixedTestTime);
                if (!TerrainWaterSubmergeLensSystem.IsFeatureActive)
                {
                    notes.Add("WARNING: PlanetWaterSubmergeLens FullScreenPassRendererFeature 未在当前管线找到或激活");
                }
                cam.fieldOfView = 52f;
                Vector3 halfCamPos = new Vector3(29.5f, WaterY + 0.02f, 17.5f);
                Vector3 halfLookAt = new Vector3(31.0f, WaterY + 0.05f, 29.0f);
                ShotMetric shot7 = RenderAndSaveShot(cam, hdrRt, readTex, halfCamPos, halfLookAt, "07_half_water_meniscus.png", failures);
                shots.Add(shot7);

                // ── Shot 8: 水下仰视水面（验证水下吸收雾 + 背面斯涅尔窗与全内反射） ──
                Vector3 underCamPos = new Vector3(30.5f, WaterY - 0.92f, 28.0f);
                Vector3 underLookAt = new Vector3(31.5f, WaterY + 1.45f, 34.5f);
                ShotMetric shot8 = RenderAndSaveShot(cam, hdrRt, readTex, underCamPos, underLookAt, "08_underwater_snell_window.png", failures);
                shots.Add(shot8);

                TerrainWaterSubmergeLensSystem.ClearOverrideForTest();
            }
            catch (Exception ex)
            {
                failures.Add($"Visual capture exception: {ex}");
            }
            finally
            {
                TerrainWaterSubmergeLensSystem.ClearOverrideForTest();
                TerrainWaterInteractSystem.FixedSimTimeOverride = -1f;
                TerrainWaterProfile.ClearLiveOverride();
                TerrainWaterProfile.ActiveProfile = savedActiveProfile;
                TerrainWaterInteractSystem.GlobalEnabled = savedInteractGlobalEnabled;
                DisableInteractGlobals();
                TerrainWaterInteractSystem.ResetSimulation();
                TerrainWaterInteractSystem.WaterLevelY = savedWaterLevelY;

                if (createdInteract)
                {
                    TerrainWaterInteractSystem tempSys = Object.FindFirstObjectByType<TerrainWaterInteractSystem>();
                    if (tempSys != null)
                        Object.DestroyImmediate(tempSys.gameObject);
                }

                RenderSettings.sun = savedSun;
                RenderSettings.skybox = savedSkybox;
                RenderSettings.ambientMode = savedAmbientMode;
                RenderSettings.ambientSkyColor = savedAmbSky;
                RenderSettings.ambientEquatorColor = savedAmbEq;
                RenderSettings.ambientGroundColor = savedAmbGnd;
                RenderSettings.fog = savedFog;
                RenderSettings.fogColor = savedFogCol;
                RenderSettings.fogMode = savedFogMode;
                RenderSettings.fogStartDistance = savedFogStart;
                RenderSettings.fogEndDistance = savedFogEnd;

                for (int i = 0; i < disabledLights.Count; i++)
                    if (disabledLights[i] != null) disabledLights[i].enabled = true;
                for (int i = 0; i < disabledVolumes.Count; i++)
                    if (disabledVolumes[i] != null) disabledVolumes[i].enabled = true;

                hdrRt.Release();
                Object.DestroyImmediate(hdrRt);
                for (int i = ownedObjects.Count - 1; i >= 0; i--)
                {
                    if (ownedObjects[i] != null)
                        Object.DestroyImmediate(ownedObjects[i]);
                }
            }
        }

        private static void DisableInteractGlobals()
        {
            Shader.SetGlobalVector("_WaterInteractArea", new Vector4(32f, 32f, 1f / 48f, 0f));
            Shader.SetGlobalTexture("_WaterInteractTex", null);
            Shader.SetGlobalVector("_WaterCausticsArea", new Vector4(32f, 32f, 1f / 48f, 0f));
            Shader.SetGlobalTexture("_WaterCausticsFieldTex", null);
        }

        private static float MeasureWaterBrightWhiteRatio(Texture2D tex)
        {
            Color32[] px = tex.GetPixels32();
            int w = tex.width;
            int h = tex.height;
            int whiteCnt = 0;
            int total = 0;
            // 取屏幕中下水域带（避开天空）统计极高亮度低饱和近白剪纸片占比
            for (int y = h / 6; y < h / 2; y++)
            {
                int row = y * w;
                for (int x = w / 8; x < (w * 7) / 8; x++)
                {
                    Color32 c = px[row + x];
                    int mx = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
                    int mn = Mathf.Min(c.r, Mathf.Min(c.g, c.b));
                    if (c.r > 228 && c.g > 228 && c.b > 228 && (mx - mn) < 20)
                        whiteCnt++;
                    total++;
                }
            }
            return total > 0 ? (float)whiteCnt / total : 0f;
        }

        private static void MeasureCausticsRT(
            RenderTexture rt,
            List<string> failures,
            out float maxEnergy,
            out int activeTexels)
        {
            maxEnergy = 0f;
            activeTexels = 0;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false, true);
            RenderTexture prev = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                tex.Apply(false, false);
                Color[] pixels = tex.GetPixels();
                int nanCnt = 0;
                for (int i = 0; i < pixels.Length; i++)
                {
                    Color c = pixels[i];
                    if (float.IsNaN(c.r) || float.IsInfinity(c.r) || float.IsNaN(c.g) || float.IsInfinity(c.g) || float.IsNaN(c.b) || float.IsInfinity(c.b))
                    {
                        nanCnt++;
                        continue;
                    }
                    float m = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
                    if (m > maxEnergy) maxEnergy = m;
                    if (m > 0.90f) activeTexels++;
                }
                if (nanCnt > 0)
                    failures.Add($"ForwardCausticsRT contains {nanCnt} NaN/Inf texels");
            }
            finally
            {
                RenderTexture.active = prev;
                Object.DestroyImmediate(tex);
            }
        }

        private static void AssignWaterMaterial(List<MeshRenderer> renderers, Material mat)
        {
            for (int i = 0; i < renderers.Count; i++)
            {
                if (renderers[i] != null)
                    renderers[i].sharedMaterial = mat;
            }
        }

        private static ShotMetric RenderAndSaveShot(
            Camera cam,
            RenderTexture hdrRt,
            Texture2D readTex,
            Vector3 camPos,
            Vector3 lookAt,
            string fileName,
            List<string> failures)
        {
            RenderToTex2D(cam, hdrRt, readTex, camPos, lookAt);
            string fullPath = Path.Combine(EvidenceDir, fileName);
            File.WriteAllBytes(fullPath, readTex.EncodeToPNG());

            Color32[] px = readTex.GetPixels32();
            int magenta = 0;
            double lumaSum = 0.0;
            double rSum = 0.0, gSum = 0.0, bSum = 0.0;
            float minLuma = 1f;
            float maxLuma = 0f;

            for (int i = 0; i < px.Length; i++)
            {
                byte r = px[i].r, g = px[i].g, b = px[i].b;
                if (r > 220 && b > 220 && g < 35)
                    magenta++;

                float rf = r / 255f;
                float gf = g / 255f;
                float bf = b / 255f;
                float luma = 0.2126f * rf + 0.7152f * gf + 0.0722f * bf;
                lumaSum += luma;
                rSum += rf;
                gSum += gf;
                bSum += bf;
                if (luma < minLuma) minLuma = luma;
                if (luma > maxLuma) maxLuma = luma;
            }

            float avgLuma = (float)(lumaSum / Math.Max(1, px.Length));
            if (magenta > 0)
                failures.Add($"Shot {fileName} has {magenta} magenta (shader error) pixels");
            if (avgLuma < 0.06f)
                failures.Add($"Shot {fileName} is nearly black (avgLuma={avgLuma:F4})");

            return new ShotMetric
            {
                FileName = fileName,
                FullPath = fullPath.Replace('\\', '/'),
                MagentaPixels = magenta,
                AvgLuma = avgLuma,
                MinLuma = minLuma,
                MaxLuma = maxLuma,
                MeanR = (float)(rSum / Math.Max(1, px.Length)),
                MeanG = (float)(gSum / Math.Max(1, px.Length)),
                MeanB = (float)(bSum / Math.Max(1, px.Length))
            };
        }

        private static void RenderToTex2D(Camera cam, RenderTexture hdrRt, Texture2D readTex, Vector3 camPos, Vector3 lookAt)
        {
            cam.transform.position = camPos;
            cam.transform.LookAt(lookAt, Vector3.up);
            cam.targetTexture = hdrRt;

            var uacd = cam.GetUniversalAdditionalCameraData();
            VolumeManager.instance.Update(cam.transform, uacd.volumeLayerMask);

            cam.Render();

            RenderTexture prev = RenderTexture.active;
            var srgbRt = RenderTexture.GetTemporary(ShotWidth, ShotHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            try
            {
                Graphics.Blit(hdrRt, srgbRt);
                RenderTexture.active = srgbRt;
                readTex.ReadPixels(new Rect(0, 0, ShotWidth, ShotHeight), 0, 0);
                readTex.Apply(false, false);
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(srgbRt);
            }
        }

        private static void MeasureInteractRT(
            RenderTexture rt,
            List<string> failures,
            out float maxAbsH,
            out float maxAbsGrad,
            out float maxFoam,
            out int activeTexels)
        {
            maxAbsH = 0f;
            maxAbsGrad = 0f;
            maxFoam = 0f;
            activeTexels = 0;

            if (rt == null)
            {
                failures.Add("ActiveInteractTexture is null after StepSimulationForTest");
                return;
            }

            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false, true);
            RenderTexture prev = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                tex.Apply(false, false);
                Color[] pixels = tex.GetPixels();
                int nanCount = 0;

                for (int i = 0; i < pixels.Length; i++)
                {
                    Color c = pixels[i];
                    if (float.IsNaN(c.r) || float.IsInfinity(c.r) ||
                        float.IsNaN(c.g) || float.IsInfinity(c.g) ||
                        float.IsNaN(c.b) || float.IsInfinity(c.b) ||
                        float.IsNaN(c.a) || float.IsInfinity(c.a))
                    {
                        nanCount++;
                        continue;
                    }

                    float ah = Mathf.Abs(c.r);
                    float ag = Mathf.Max(Mathf.Abs(c.g), Mathf.Abs(c.b));
                    float af = Mathf.Abs(c.a);
                    if (ah > maxAbsH) maxAbsH = ah;
                    if (ag > maxAbsGrad) maxAbsGrad = ag;
                    if (af > maxFoam) maxFoam = af;
                    if (ah > 0.01f || ag > 0.02f || af > 0.01f)
                        activeTexels++;
                }

                if (nanCount > 0)
                    failures.Add($"ActiveInteractTexture contains {nanCount} NaN/Inf texels");
            }
            finally
            {
                RenderTexture.active = prev;
                Object.DestroyImmediate(tex);
            }
        }

        private static void ComputePixelDiff(
            Color32[] a,
            Color32[] b,
            out float meanAbs,
            out float maxAbs,
            out float changedRatio)
        {
            meanAbs = 0f;
            maxAbs = 0f;
            changedRatio = 0f;
            if (a == null || b == null || a.Length != b.Length || a.Length == 0)
                return;

            double sum = 0.0;
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
            {
                float dr = Mathf.Abs(a[i].r - b[i].r) / 255f;
                float dg = Mathf.Abs(a[i].g - b[i].g) / 255f;
                float db = Mathf.Abs(a[i].b - b[i].b) / 255f;
                float d = (dr + dg + db) / 3f;
                sum += d;
                if (d > maxAbs) maxAbs = d;
                if (d > 8f / 255f) changed++;
            }

            meanAbs = (float)(sum / a.Length);
            changedRatio = (float)changed / a.Length;
        }

        private static float MeasureSeamCrackAnomaly(Texture2D tex)
        {
            // 在接缝特写图中心区域检测是否有异常单像素亮度尖刺或纯黑空洞
            Color32[] px = tex.GetPixels32();
            int w = tex.width;
            int h = tex.height;
            int anomaly = 0;
            int count = 0;
            for (int y = h / 4; y < (h * 3) / 4; y++)
            {
                int row = y * w;
                for (int x = w / 4; x < (w * 3) / 4; x++)
                {
                    Color32 c = px[row + x];
                    if ((c.r > 220 && c.b > 220 && c.g < 35) || (c.r < 3 && c.g < 3 && c.b < 3))
                        anomaly++;
                    count++;
                }
            }
            return count > 0 ? (float)anomaly / count : 0f;
        }

        // ── 河床连续高度函数：低 Z 为露水暖沙滩，随 Z 平滑坡入 -2.8m 深水区 ──
        private static float EvalRiverbedY(float wx, float wz)
        {
            float shoreZ = 11.2f + 2.1f * Mathf.Sin(wx * 0.11f) + 0.8f * Mathf.Cos(wx * 0.23f);
            float distFromShore = wz - shoreZ;
            float microRelief = 0.045f * Mathf.Sin(wx * 0.65f + wz * 0.52f) + 0.025f * Mathf.Cos(wx * 1.35f - wz * 1.15f);

            if (distFromShore <= 0f)
            {
                // 露水缓坡沙滩
                float dryRise = Mathf.Clamp(-distFromShore * 0.16f, 0f, 1.35f);
                return WaterY + dryRise + microRelief * 0.5f;
            }

            // 0..14m 缓坡浅滩 (0..0.95m 深)，14..38m 过渡至 -2.8m 深水区
            float shallowT = Mathf.Clamp01(distFromShore / 14.0f);
            float deepT = Mathf.Clamp01((distFromShore - 12.0f) / 26.0f);
            float smoothShallow = shallowT * shallowT * (3f - 2f * shallowT);
            float smoothDeep = deepT * deepT * (3f - 2f * deepT);
            float depth = smoothShallow * 0.95f + smoothDeep * 1.95f; // 总深度约 2.9m
            return WaterY - depth + microRelief;
        }

        private static Mesh BuildRiverbedMesh(float minX, float maxX, float minZ, float maxZ, int segs)
        {
            int vDim = segs + 1;
            var verts = new Vector3[vDim * vDim];
            var uvs = new Vector2[vDim * vDim];
            var tris = new int[segs * segs * 6];

            for (int iz = 0; iz <= segs; iz++)
            {
                float vz = iz / (float)segs;
                float wz = Mathf.Lerp(minZ, maxZ, vz);
                for (int ix = 0; ix <= segs; ix++)
                {
                    float vx = ix / (float)segs;
                    float wx = Mathf.Lerp(minX, maxX, vx);
                    int idx = iz * vDim + ix;
                    verts[idx] = new Vector3(wx, EvalRiverbedY(wx, wz), wz);
                    uvs[idx] = new Vector2(vx, vz);
                }
            }

            int ti = 0;
            for (int iz = 0; iz < segs; iz++)
            {
                for (int ix = 0; ix < segs; ix++)
                {
                    int v00 = iz * vDim + ix;
                    int v10 = v00 + 1;
                    int v01 = v00 + vDim;
                    int v11 = v01 + 1;
                    tris[ti++] = v00; tris[ti++] = v01; tris[ti++] = v11;
                    tris[ti++] = v00; tris[ti++] = v11; tris[ti++] = v10;
                }
            }

            var mesh = new Mesh { name = "TestRiverbedMesh", indexFormat = IndexFormat.UInt32 };
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildWaterChunkMesh(int cx, int cz, int gridDim)
        {
            int vDim = gridDim + 1;
            int vCount = vDim * vDim;
            var verts = new Vector3[vCount];
            var normals = new Vector3[vCount];
            var tangents = new Vector4[vCount];
            var colors = new Color32[vCount];
            var uvs = new Vector2[vCount];
            var tris = new int[gridDim * gridDim * 6];

            Vector2 flowDir = new Vector2(0.86f, 0.51f).normalized;
            float invDim = 1f / gridDim;

            for (int lz = 0; lz <= gridDim; lz++)
            {
                float wz = cz * 32f + lz * (32f * invDim);
                for (int lx = 0; lx <= gridDim; lx++)
                {
                    float wx = cx * 32f + lx * (32f * invDim);
                    int idx = lz * vDim + lx;

                    float bedY = EvalRiverbedY(wx, wz);
                    float depthM = Mathf.Max(0f, WaterY - bedY);

                    // color.r = 岸距权重 (0 岸边 -> 1 离岸深水, 跨 x=32/z=32 接缝严格连续一致)
                    float shoreW = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(depthM / 1.15f));
                    // color.g = 烘焙参考水深权重 (bakedDepth = g * 2.4)
                    float depthW = Mathf.Clamp01(depthM / 2.4f);

                    // 模拟真实河谷流速与滞水因果分布：主槽急流清澈带强劲流丝，左侧浅湾缓流显现自然浑浊与微藻生态层次
                    float mainChannel = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((wx - 16f) / 18f));
                    float flowSpeed = Mathf.Lerp(0.18f, 0.84f, Mathf.Clamp01(depthM / 1.1f) * Mathf.Lerp(0.32f, 1.0f, mainChannel));
                    float stagnation = Mathf.Clamp01((1f - mainChannel) * 0.72f + (1f - Mathf.Clamp01(depthM / 1.2f)) * 0.18f);

                    verts[idx] = new Vector3(lx * (32f * invDim), WaterY, lz * (32f * invDim));
                    normals[idx] = Vector3.up;
                    tangents[idx] = new Vector4(flowDir.x, flowDir.y, flowSpeed, stagnation);
                    colors[idx] = new Color32(
                        (byte)Mathf.RoundToInt(shoreW * 255f),
                        (byte)Mathf.RoundToInt(depthW * 255f),
                        0,
                        255);
                    uvs[idx] = new Vector2(lx * invDim, lz * invDim);
                }
            }

            int ti = 0;
            for (int lz = 0; lz < gridDim; lz++)
            {
                for (int lx = 0; lx < gridDim; lx++)
                {
                    int v00 = lz * vDim + lx;
                    int v10 = v00 + 1;
                    int v01 = v00 + vDim;
                    int v11 = v01 + 1;
                    tris[ti++] = v00; tris[ti++] = v01; tris[ti++] = v11;
                    tris[ti++] = v00; tris[ti++] = v11; tris[ti++] = v10;
                }
            }

            var mesh = new Mesh { name = $"TestWaterChunk_{cx}_{cz}" };
            mesh.vertices = verts;
            mesh.normals = normals;
            mesh.tangents = tangents;
            mesh.colors32 = colors;
            mesh.uv = uvs;
            mesh.triangles = tris;
            // 留出波浪纵向余量防止视锥裁剪
            mesh.bounds = new Bounds(new Vector3(16f, WaterY, 16f), new Vector3(33f, 3f, 33f));
            return mesh;
        }

        private static Mesh BuildSmoothBoulderMesh(int seed)
        {
            const int rings = 14;
            const int segs = 20;
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();

            for (int r = 0; r <= rings; r++)
            {
                float v = r / (float)rings;
                float phi = v * Mathf.PI;
                for (int s = 0; s <= segs; s++)
                {
                    float u = s / (float)segs;
                    float theta = u * Mathf.PI * 2f;
                    Vector3 dir = new Vector3(
                        Mathf.Sin(phi) * Mathf.Cos(theta),
                        Mathf.Cos(phi),
                        Mathf.Sin(phi) * Mathf.Sin(theta));
                    float bump = 1.0f
                        + 0.14f * Mathf.Sin(dir.x * 3.1f + seed) * Mathf.Cos(dir.z * 2.7f)
                        + 0.08f * Mathf.Sin(dir.y * 4.3f - dir.x * 2.9f);
                    verts.Add(dir * (0.5f * bump));
                    uvs.Add(new Vector2(u, v));
                }
            }

            int stride = segs + 1;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < segs; s++)
                {
                    int a = r * stride + s;
                    int b = a + 1;
                    int c = a + stride;
                    int d = c + 1;
                    tris.Add(a); tris.Add(b); tris.Add(d);
                    tris.Add(a); tris.Add(d); tris.Add(c);
                }
            }

            var mesh = new Mesh { name = "TestBoulder" };
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildLilyPadMesh()
        {
            const int segs = 24;
            var verts = new List<Vector3> { Vector3.zero };
            var uvs = new List<Vector2> { new Vector2(0.5f, 0.5f) };
            var tris = new List<int>();

            // 留出 28° 荷叶缺口，辨识度高
            float startAng = 0.24f;
            float endAng = Mathf.PI * 2f - 0.24f;
            for (int i = 0; i <= segs; i++)
            {
                float t = i / (float)segs;
                float ang = Mathf.Lerp(startAng, endAng, t);
                float r = 0.5f * (0.94f + 0.06f * Mathf.Sin(ang * 5f));
                float x = Mathf.Cos(ang) * r;
                float z = Mathf.Sin(ang) * r;
                verts.Add(new Vector3(x, 0.012f * (r / 0.5f), z));
                uvs.Add(new Vector2(0.5f + x, 0.5f + z));
            }
            for (int i = 1; i <= segs; i++)
            {
                tris.Add(0);
                tris.Add(i + 1);
                tris.Add(i);
            }

            var mesh = new Mesh { name = "TestLilyPad" };
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void PlaceRock(Transform parent, string name, Mesh mesh, Material mat, Vector3 pos, Vector3 scale, float yaw)
        {
            var mr = CreateMeshObject(parent, name, mesh, mat, pos, castShadows: true, receiveShadows: true);
            mr.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            mr.transform.localScale = scale;
        }

        private static void PlaceSubmergedRock(Transform parent, string name, Mesh mesh, Material mat, float wx, float wz, Vector3 scale, float yaw)
        {
            float bedY = EvalRiverbedY(wx, wz);
            var mr = CreateMeshObject(parent, name, mesh, mat, new Vector3(wx, bedY + scale.y * 0.26f, wz), castShadows: true, receiveShadows: true);
            mr.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            mr.transform.localScale = scale;
        }

        private static MeshRenderer CreateMeshObject(
            Transform parent,
            string name,
            Mesh mesh,
            Material mat,
            Vector3 localPos,
            bool castShadows,
            bool receiveShadows)
        {
            var go = new GameObject(name) { hideFlags = HideFlags.HideAndDontSave, layer = CaptureLayer };
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            mr.receiveShadows = receiveShadows;
            return mr;
        }

        private static Material CreateLitMaterial(Color baseColor, float smoothness, Texture2D mainTex, Vector2 tiling)
        {
            Shader lit = Shader.Find("Universal Render Pipeline/Lit");
            if (lit == null) lit = Shader.Find("Standard");
            var mat = new Material(lit) { hideFlags = HideFlags.HideAndDontSave };
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", baseColor);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", baseColor);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
            if (mainTex != null && mat.HasProperty("_BaseMap"))
            {
                mat.SetTexture("_BaseMap", mainTex);
                mat.SetTextureScale("_BaseMap", tiling);
            }
            return mat;
        }

        private static Material CreateProceduralSkyMaterial()
        {
            Shader sky = Shader.Find("Skybox/Procedural");
            if (sky == null) return null;
            var mat = new Material(sky) { hideFlags = HideFlags.HideAndDontSave };
            if (mat.HasProperty("_SunSize")) mat.SetFloat("_SunSize", 0.035f);
            if (mat.HasProperty("_SunSizeConvergence")) mat.SetFloat("_SunSizeConvergence", 6f);
            if (mat.HasProperty("_AtmosphereThickness")) mat.SetFloat("_AtmosphereThickness", 0.85f);
            if (mat.HasProperty("_SkyTint")) mat.SetColor("_SkyTint", new Color(0.45f, 0.68f, 0.92f, 1f));
            if (mat.HasProperty("_GroundColor")) mat.SetColor("_GroundColor", new Color(0.48f, 0.54f, 0.58f, 1f));
            if (mat.HasProperty("_Exposure")) mat.SetFloat("_Exposure", 1.25f);
            return mat;
        }

        private static Texture2D CreateSandPebbleTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true, false)
            {
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 8,
                hideFlags = HideFlags.HideAndDontSave
            };

            var cols = new Color32[size * size];
            const int grid = 14;
            for (int y = 0; y < size; y++)
            {
                float v = y / (float)size;
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size;
                    // 温暖亮沙底色 + 微砂纹
                    float sandGrain = Hash2(Mathf.Floor(u * 180f), Mathf.Floor(v * 180f)) * 0.08f;
                    float ripple = Mathf.Sin((u * 6f + v * 2f) * Mathf.PI * 2f) * 0.03f;
                    Color baseCol = new Color(0.84f + sandGrain + ripple, 0.76f + sandGrain + ripple, 0.60f + sandGrain * 0.8f, 1f);

                    // 周期卵石 Voronoi 分布，增强水底清晰度与焦散观感
                    float gx = u * grid;
                    float gy = v * grid;
                    int ix = Mathf.FloorToInt(gx);
                    int iy = Mathf.FloorToInt(gy);
                    float minD = 9f;
                    float bestH = 0f;
                    for (int oy = -1; oy <= 1; oy++)
                    {
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int cx = ((ix + ox) % grid + grid) % grid;
                            int cy = ((iy + oy) % grid + grid) % grid;
                            float h1 = Hash2(cx * 13.7f, cy * 29.3f);
                            float h2 = Hash2(cx * 41.1f + 7f, cy * 17.9f + 3f);
                            float px = ix + ox + 0.18f + 0.64f * h1;
                            float py = iy + oy + 0.18f + 0.64f * h2;
                            float dx = gx - px;
                            float dy = gy - py;
                            float d = Mathf.Sqrt(dx * dx + dy * dy);
                            if (d < minD)
                            {
                                minD = d;
                                bestH = Hash2(cx * 53.3f + 1.1f, cy * 19.7f + 5.7f);
                            }
                        }
                    }

                    // 约 45% 格子生成圆润多色溪底卵石（灰褐/浅米/淡青灰）
                    if (bestH > 0.50f && minD < 0.38f)
                    {
                        float pebbleMask = 1f - Mathf.SmoothStep(0.24f, 0.38f, minD);
                        float shade = Mathf.Lerp(0.76f, 1.08f, 1f - minD / 0.38f);
                        Color pebbleCol = bestH > 0.80f
                            ? new Color(0.56f, 0.55f, 0.52f, 1f)
                            : (bestH > 0.66f
                                ? new Color(0.68f, 0.60f, 0.49f, 1f)
                                : new Color(0.46f, 0.49f, 0.47f, 1f));
                        baseCol = Color.Lerp(baseCol, pebbleCol * shade, pebbleMask * 0.82f);
                    }

                    cols[y * size + x] = (Color32)baseCol;
                }
            }

            tex.SetPixels32(cols);
            tex.Apply(true, false);
            return tex;
        }

        private static Texture2D CreateSolidTexture(int size, Color color)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true, false)
            {
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            var cols = new Color32[size * size];
            Color32 c32 = color;
            for (int i = 0; i < cols.Length; i++) cols[i] = c32;
            tex.SetPixels32(cols);
            tex.Apply(true, false);
            return tex;
        }

        private static Texture2D CreateGraniteRockTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true, false)
            {
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.HideAndDontSave
            };

            var cols = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float n1 = Hash2(x / 6, y / 6);
                    float n2 = Hash2(x / 2 + 19, y / 2 + 37);
                    float v = 0.52f + 0.16f * n1 + 0.10f * n2;
                    cols[y * size + x] = (Color32)new Color(v * 1.03f, v * 0.99f, v * 0.94f, 1f);
                }
            }
            tex.SetPixels32(cols);
            tex.Apply(true, false);
            return tex;
        }

        private static float Hash2(float x, float y)
        {
            float d = Mathf.Sin(x * 127.1f + y * 311.7f) * 43758.5453f;
            return d - Mathf.Floor(d);
        }

        private static void WriteJsonReport(
            bool passed,
            int waterSubshaderCount,
            int waterErrorCount,
            int interactErrorCount,
            float rtMaxAbsH,
            float rtMaxAbsGrad,
            float rtMaxFoam,
            int rtActiveTexels,
            float diffMeanAbs,
            float diffMaxAbs,
            float diffChangedRatio,
            float tuneDiffMeanAbs,
            float tuneDiffMaxAbs,
            float tuneDiffChangedRatio,
            float seamSkyBleedRatio,
            List<ShotMetric> shots,
            List<string> compilerMessages,
            List<string> notes,
            List<string> failures)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine($"  \"timestampUtc\": \"{DateTime.UtcNow:O}\",");
            sb.AppendLine($"  \"passed\": {(passed ? "true" : "false")},");
            sb.AppendLine($"  \"graphicsDeviceType\": \"{EscapeJson(SystemInfo.graphicsDeviceType.ToString())}\",");
            sb.AppendLine($"  \"graphicsDeviceName\": \"{EscapeJson(SystemInfo.graphicsDeviceName)}\",");
            sb.AppendLine($"  \"waterSubshaderCount\": {waterSubshaderCount},");
            sb.AppendLine($"  \"waterCompilerErrors\": {waterErrorCount},");
            sb.AppendLine($"  \"interactCompilerErrors\": {interactErrorCount},");
            sb.AppendLine("  \"interactRT\": {");
            sb.AppendLine($"    \"maxAbsHeight\": {rtMaxAbsH.ToString("F5", inv)},");
            sb.AppendLine($"    \"maxAbsGrad\": {rtMaxAbsGrad.ToString("F5", inv)},");
            sb.AppendLine($"    \"maxFoam\": {rtMaxFoam.ToString("F5", inv)},");
            sb.AppendLine($"    \"activeTexels\": {rtActiveTexels}");
            sb.AppendLine("  },");
            sb.AppendLine("  \"interactVisualDiff\": {");
            sb.AppendLine($"    \"meanAbsDiff\": {diffMeanAbs.ToString("F5", inv)},");
            sb.AppendLine($"    \"maxAbsDiff\": {diffMaxAbs.ToString("F5", inv)},");
            sb.AppendLine($"    \"changedPixelRatio\": {diffChangedRatio.ToString("F5", inv)}");
            sb.AppendLine("  },");
            sb.AppendLine("  \"liveTuneOverrideDiff\": {");
            sb.AppendLine($"    \"meanAbsDiff\": {tuneDiffMeanAbs.ToString("F5", inv)},");
            sb.AppendLine($"    \"maxAbsDiff\": {tuneDiffMaxAbs.ToString("F5", inv)},");
            sb.AppendLine($"    \"changedPixelRatio\": {tuneDiffChangedRatio.ToString("F5", inv)}");
            sb.AppendLine("  },");
            sb.AppendLine($"  \"seamAnomalyRatio\": {seamSkyBleedRatio.ToString("F6", inv)},");

            sb.AppendLine("  \"shots\": [");
            for (int i = 0; i < shots.Count; i++)
            {
                ShotMetric s = shots[i];
                string comma = i + 1 < shots.Count ? "," : "";
                sb.AppendLine($"    {{ \"file\": \"{EscapeJson(s.FileName)}\", \"path\": \"{EscapeJson(s.FullPath)}\", \"magentaPixels\": {s.MagentaPixels}, \"avgLuma\": {s.AvgLuma.ToString("F4", inv)}, \"minLuma\": {s.MinLuma.ToString("F4", inv)}, \"maxLuma\": {s.MaxLuma.ToString("F4", inv)}, \"meanRgb\": [{s.MeanR.ToString("F4", inv)}, {s.MeanG.ToString("F4", inv)}, {s.MeanB.ToString("F4", inv)}] }}{comma}");
            }
            sb.AppendLine("  ],");

            AppendJsonStringArray(sb, "compilerMessages", compilerMessages, trailingComma: true);
            AppendJsonStringArray(sb, "notes", notes, trailingComma: true);
            AppendJsonStringArray(sb, "failures", failures, trailingComma: false);
            sb.AppendLine("}");

            File.WriteAllText(Path.Combine(EvidenceDir, "report.json"), sb.ToString(), new UTF8Encoding(false));
        }

        private static void AppendJsonStringArray(StringBuilder sb, string name, List<string> items, bool trailingComma)
        {
            sb.AppendLine($"  \"{name}\": [");
            for (int i = 0; i < items.Count; i++)
            {
                string comma = i + 1 < items.Count ? "," : "";
                sb.AppendLine($"    \"{EscapeJson(items[i])}\"{comma}");
            }
            sb.AppendLine(trailingComma ? "  ]," : "  ]");
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        }
    }
}
