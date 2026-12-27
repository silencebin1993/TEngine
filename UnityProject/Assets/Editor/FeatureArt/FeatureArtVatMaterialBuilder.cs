using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// 六足 VAT 实例化材质与贴图导入配置生成器（纯命令行 -executeMethod 入口，严禁注册菜单项）。
    /// 用法：-executeMethod BinGames.EditorTools.FeatureArt.FeatureArtVatMaterialBuilder.BuildFromCommandLine
    /// </summary>
    public static class FeatureArtVatMaterialBuilder
    {
        const string VatTexPath = "Assets/GameRes/Raw/Actor/Machine/Textures/mch_player_legged_vat_position.png";
        const string VatMetaPath = "Assets/GameRes/Raw/Actor/Machine/Textures/mch_player_legged_vat_meta.json";
        const string VatMatDir = "Assets/GameRes/Raw/Materials/Machine";
        const string VatMatPath = VatMatDir + "/mch_player_legged_vat_material.mat";
        const string ShaderPath = "Assets/GameRes/Raw/Effects/Shaders/UrpLeggedVatInstanced.shader";
        const string ShaderName = "BinGames/UrpLeggedVatInstanced";
        const string BaseAlbedoPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_base_albedo.png";
        const string BaseNormalPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_base_normal.png";

        [Serializable]
        sealed class VatMeta
        {
            public int vertexCount;
            public int frameCount;
            public float fps;
            public int vertsPerRow;
            public int rowsPerFrame;
            public int texWidth;
            public int texHeight;
            public float[] posMin;
            public float[] posMax;
        }

        public static void BuildFromCommandLine()
        {
            try
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                if (!ConfigureVatTextureImporter(out var err))
                {
                    Debug.LogError($"[VAT_BUILD_FAIL] {err}");
                    ExitBatch(1);
                    return;
                }

                var metaAbs = AbsFromAsset(VatMetaPath);
                if (!File.Exists(metaAbs))
                {
                    Debug.LogError($"[VAT_BUILD_FAIL] 缺少 VAT 元数据：{VatMetaPath}");
                    ExitBatch(1);
                    return;
                }

                var meta = JsonUtility.FromJson<VatMeta>(File.ReadAllText(metaAbs));
                if (meta == null || meta.posMin == null || meta.posMin.Length < 3 || meta.posMax == null || meta.posMax.Length < 3)
                {
                    Debug.LogError($"[VAT_BUILD_FAIL] VAT 元数据无效：{VatMetaPath}");
                    ExitBatch(1);
                    return;
                }

                EnsureAssetFolder(VatMatDir);

                var shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderPath) ?? Shader.Find(ShaderName);
                if (shader == null)
                {
                    Debug.LogError($"[VAT_BUILD_FAIL] 找不到 Shader：{ShaderName}（{ShaderPath}）");
                    ExitBatch(1);
                    return;
                }

                var mat = AssetDatabase.LoadAssetAtPath<Material>(VatMatPath);
                if (mat == null)
                {
                    mat = new Material(shader) { name = "mch_player_legged_vat_material" };
                    AssetDatabase.CreateAsset(mat, VatMatPath);
                    mat = AssetDatabase.LoadAssetAtPath<Material>(VatMatPath);
                }
                else
                {
                    mat.shader = shader;
                }

                var vatTex = AssetDatabase.LoadAssetAtPath<Texture2D>(VatTexPath);
                var baseAlbedo = AssetDatabase.LoadAssetAtPath<Texture2D>(BaseAlbedoPath);
                var baseNormal = AssetDatabase.LoadAssetAtPath<Texture2D>(BaseNormalPath);

                if (vatTex == null)
                {
                    Debug.LogError($"[VAT_BUILD_FAIL] 无法加载 VAT 贴图：{VatTexPath}");
                    ExitBatch(1);
                    return;
                }

                mat.enableInstancing = true;
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
                if (baseAlbedo != null && mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", baseAlbedo);
                if (baseNormal != null && mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", baseNormal);
                if (mat.HasProperty("_VatPositionTex")) mat.SetTexture("_VatPositionTex", vatTex);
                if (mat.HasProperty("_VatPosMin")) mat.SetVector("_VatPosMin", new Vector4(meta.posMin[0], meta.posMin[1], meta.posMin[2], 0f));
                if (mat.HasProperty("_VatPosMax")) mat.SetVector("_VatPosMax", new Vector4(meta.posMax[0], meta.posMax[1], meta.posMax[2], 0f));
                if (mat.HasProperty("_VatFrameCount")) mat.SetFloat("_VatFrameCount", meta.frameCount);
                if (mat.HasProperty("_VatFps")) mat.SetFloat("_VatFps", meta.fps);
                if (mat.HasProperty("_VatTexSize")) mat.SetVector("_VatTexSize", new Vector4(meta.texWidth, meta.texHeight, meta.vertsPerRow, meta.rowsPerFrame));
                if (mat.HasProperty("_VatVertexOffset")) mat.SetFloat("_VatVertexOffset", 0f);
                if (mat.HasProperty("_VatPhase")) mat.SetFloat("_VatPhase", 0f);
                if (mat.HasProperty("_VatSpeed")) mat.SetFloat("_VatSpeed", 1f);

                EditorUtility.SetDirty(mat);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                Debug.Log(
                    $"[VAT_BUILD_OK] mat={VatMatPath} shader={shader.name} instancing={mat.enableInstancing} " +
                    $"vatTex={VatTexPath} ({meta.texWidth}x{meta.texHeight}, verts={meta.vertexCount}, frames={meta.frameCount}, fps={meta.fps})");
                ExitBatch(0);
            }
            catch (Exception e)
            {
                Debug.LogError($"[VAT_BUILD_FAIL] {e}");
                ExitBatch(1);
            }
        }

        static bool ConfigureVatTextureImporter(out string error)
        {
            error = null;
            if (!File.Exists(AbsFromAsset(VatTexPath)))
            {
                error = $"缺少 VAT 位置贴图：{VatTexPath}";
                return false;
            }

            AssetDatabase.ImportAsset(VatTexPath, ImportAssetOptions.ForceUpdate);
            var ti = AssetImporter.GetAtPath(VatTexPath) as TextureImporter;
            if (ti == null)
            {
                error = $"无法获取 TextureImporter：{VatTexPath}";
                return false;
            }

            ti.textureType = TextureImporterType.Default;
            ti.sRGBTexture = false;
            ti.mipmapEnabled = false;
            ti.filterMode = FilterMode.Point;
            ti.wrapMode = TextureWrapMode.Clamp;
            ti.npotScale = TextureImporterNPOTScale.None;
            ti.anisoLevel = 0;
            ti.textureCompression = TextureImporterCompression.Uncompressed;
            ti.maxTextureSize = 2048;

            var def = ti.GetDefaultPlatformTextureSettings();
            def.textureCompression = TextureImporterCompression.Uncompressed;
            def.maxTextureSize = 2048;
            ti.SetPlatformTextureSettings(def);

            ti.SaveAndReimport();
            return true;
        }

        static void EnsureAssetFolder(string assetFolder)
        {
            assetFolder = assetFolder.Replace('\\', '/').TrimEnd('/');
            if (AssetDatabase.IsValidFolder(assetFolder))
            {
                return;
            }

            var parts = assetFolder.Split('/');
            var cur = parts[0];
            for (var i = 1; i < parts.Length; i++)
            {
                var next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    AssetDatabase.CreateFolder(cur, parts[i]);
                }

                cur = next;
            }
        }

        static string AbsFromAsset(string assetPath)
        {
            var p = (assetPath ?? "").Replace('\\', '/');
            var proj = Directory.GetParent(Application.dataPath)?.FullName ?? "";
            return Path.GetFullPath(Path.Combine(proj, p));
        }

        static void ExitBatch(int code)
        {
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(code);
            }
        }
    }
}
