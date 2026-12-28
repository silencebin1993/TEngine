using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// 混元整包母带（FBX/OBJ）→ 游戏可用 Prefab。
    /// Prefab：单 MeshFilter + MeshRenderer，材质为可换的 <c>{canonical}_runtime.mat</c>
    /// （当前管线的 Lit：URP 下 URP Lit、Built-in 下 Standard，见 PresentationMaterials；+ 整包贴图 + GPU Instancing）。禁止改成 SimBioGlass。
    /// 母带 FBX/OBJ 仍留在整包；catalog.location 绑 Prefab（文件名去扩展名仍 = canonical）。
    /// </summary>
    public static class FeatureArtGamePrefabBaker
    {
        public const string RuntimeMatSuffix = "_runtime";
        // FG15-PL-01（MERGE-PLAN §5.3）：跟着当前管线取 Lit，切 URP 后新烘焙的材质不再是会画成品红的 Standard
        static string DefaultRuntimeShader => BinGames.Presentation.PresentationMaterials.ShaderName(BinGames.Presentation.PresentationMaterialUse.Lit);
        const string RawPrefix = "Assets/GameRes/Raw/";
        const string PreviewStepRootPrefix = "Assets/PresentationLab/ArtPreview/_StepPreview/";
        const string PreviewHighPolyRootPrefix = "Assets/PresentationLab/ArtPreview/_HighPoly/";
        static readonly Regex DupSuffixRegex = new Regex(@"(?:[\._]\d{3})$", RegexOptions.Compiled);

        /// <summary>story-018：改 internal 供 <see cref="FeatureArtPackageIngest"/> 判定选中目录是否为合法整包根的直接子文件夹。</summary>
        internal static IEnumerable<string> PackageRoots => FeatureArtCatalogIO.Load().slots
            .Where(s => s != null && !s.retired && s.bindKind == "InstancedMesh" && !string.IsNullOrEmpty(s.folderHint))
            .Select(s => FeatureArtWorkspace.ValidateFolder(s.folderHint, "Assets/GameRes/Raw"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>在整包内烘焙/覆盖 <c>{canonical}.prefab</c> 与 <c>{canonical}_runtime.mat</c>。</summary>
        public static bool TryBakePackage(string packageDir, string canonical, out GameObject prefab, out string error)
        {
            return TryBakePackage(packageDir, canonical, saveAssets: true, out prefab, out error);
        }

        /// <summary>在整包内烘焙/覆盖 <c>{canonical}.prefab</c> 与 <c>{canonical}_runtime.mat</c>；
        /// 批处理可传 <paramref name="saveAssets"/>=false 由调用方在批末统一存盘提速。</summary>
        public static bool TryBakePackage(string packageDir, string canonical, bool saveAssets, out GameObject prefab, out string error)
        {
            return TryBakePackageCore(packageDir, canonical, allowPreviewRoot: false, saveAssets: saveAssets, out prefab, out error);
        }

        /// <summary>步骤临时预览专用烘焙（位于 <c>Assets/PresentationLab/ArtPreview/_StepPreview/</c>，不修改 catalog 与 workspace）。</summary>
        public static bool TryBakePreviewPackage(string packageDir, string canonical, out GameObject prefab, out string error)
        {
            packageDir = (packageDir ?? "").Replace('\\', '/').TrimEnd('/');
            canonical = (canonical ?? "").Trim();
            if (!packageDir.StartsWith(PreviewStepRootPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                prefab = null;
                error = $"预览包路径必须位于 {PreviewStepRootPrefix} 下：{packageDir}";
                return false;
            }

            FeatureArtPackageIngest.NormalizeTextures(packageDir, canonical);
            return TryBakePackageCore(packageDir, canonical, allowPreviewRoot: true, saveAssets: true, out prefab, out error);
        }

        /// <summary>1M 级高模对照预览专用烘焙（位于 <c>Assets/PresentationLab/ArtPreview/_HighPoly/</c>）：
        /// 启用 UInt32 索引无损导入，完整保留多槽语义纯色 PBR 材质，并对轮组/履带等辅件复用磁盘贴图。</summary>
        public static bool TryBakeHighPolyPreview(string packageDir, string canonical, out GameObject prefab, out string error)
        {
            prefab = null;
            error = null;
            packageDir = (packageDir ?? "").Replace('\\', '/').TrimEnd('/');
            canonical = (canonical ?? "").Trim();
            if (string.IsNullOrEmpty(packageDir) || string.IsNullOrEmpty(canonical))
            {
                error = "packageDir / canonical 为空。";
                return false;
            }

            if (!packageDir.StartsWith(PreviewHighPolyRootPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                error = $"高模预览包路径必须位于 {PreviewHighPolyRootPrefix} 下：{packageDir}";
                return false;
            }

            if (!TryFindSourceModel(packageDir, canonical, out var modelPath))
            {
                error = $"高模预览包内找不到母带模型（{canonical}_src.fbx/.obj）。";
                return false;
            }

            var importer = AssetImporter.GetAtPath(modelPath) as ModelImporter;
            if (importer != null)
            {
                var changed = false;
                if (importer.indexFormat != ModelImporterIndexFormat.UInt32)
                {
                    importer.indexFormat = ModelImporterIndexFormat.UInt32;
                    changed = true;
                }
                if (importer.importNormals != ModelImporterNormals.Import)
                {
                    importer.importNormals = ModelImporterNormals.Import;
                    changed = true;
                }
                if (importer.meshCompression != ModelImporterMeshCompression.Off)
                {
                    importer.meshCompression = ModelImporterMeshCompression.Off;
                    changed = true;
                }
                if (importer.materialImportMode != ModelImporterMaterialImportMode.ImportViaMaterialDescription)
                {
                    importer.materialImportMode = ModelImporterMaterialImportMode.ImportViaMaterialDescription;
                    changed = true;
                }
                if (changed)
                {
                    importer.SaveAndReimport();
                }
            }

            FeatureArtPackageIngest.NormalizeTextures(packageDir, canonical);

            var modelGo = AssetDatabase.LoadAssetAtPath<GameObject>(modelPath);
            if (modelGo == null)
            {
                error = $"无法加载高模 FBX：{modelPath}";
                return false;
            }

            var matCache = new Dictionary<Material, Material>();
            var prefabPath = $"{packageDir}/{canonical}.prefab";
            var go = new GameObject(canonical);
            try
            {
                CloneHighPolyHierarchy(modelGo.transform, go.transform, packageDir, canonical, matCache);
                prefab = PrefabUtility.SaveAsPrefabAsset(go, prefabPath);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }

            if (prefab == null)
            {
                error = $"SaveAsPrefabAsset 失败：{prefabPath}";
                return false;
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            return prefab != null;
        }

        static readonly string[] AuxNodePrefixes =
        {
            "p_aux", "p_drill", "p_blade", "p_turret", "p_cradle", "p_barrel", "p_mortar",
            "p_arm", "p_leg", "p_foot", "p_head", "p_door", "p_wing", "p_jaw", "p_claw",
            "p_cannon", "p_emitter", "p_module", "p_wheel", "p_fender", "p_track",
            "p_sprocket", "p_idler", "p_roller",
            "p_suspend", "p_uplink", "p_skirt", "p_filler", "kit_",
            "p_thruster", "p_rotor", "p_piston", "p_shield", "p_pod", "p_crest", "p_ring", "p_spade",
        };

        static bool IsAuxNodeName(string nodeName)
        {
            var n = (nodeName ?? "").Trim().ToLowerInvariant();
            foreach (var pfx in AuxNodePrefixes)
            {
                if (n.StartsWith(pfx, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        static void CloneHighPolyHierarchy(
            Transform srcParent,
            Transform dstParent,
            string packageDir,
            string canonical,
            Dictionary<Material, Material> matCache)
        {
            if (srcParent == null || dstParent == null)
            {
                return;
            }

            for (var i = 0; i < srcParent.childCount; i++)
            {
                var srcChild = srcParent.GetChild(i);
                var dstChild = new GameObject(srcChild.name);
                dstChild.transform.SetParent(dstParent, false);
                dstChild.transform.localPosition = srcChild.localPosition;
                dstChild.transform.localRotation = srcChild.localRotation;
                dstChild.transform.localScale = srcChild.localScale;

                var srcMf = srcChild.GetComponent<MeshFilter>();
                var srcMr = srcChild.GetComponent<MeshRenderer>();
                if (srcMf != null && srcMf.sharedMesh != null)
                {
                    dstChild.AddComponent<MeshFilter>().sharedMesh = srcMf.sharedMesh;
                    var dstMr = dstChild.AddComponent<MeshRenderer>();
                    var srcMats = srcMr != null ? srcMr.sharedMaterials : Array.Empty<Material>();
                    var mapped = new Material[Math.Max(1, srcMats.Length)];
                    if (srcMats.Length == 0)
                    {
                        mapped[0] = EnsureHighPolySemanticMaterial(packageDir, canonical, null, matCache);
                    }
                    else
                    {
                        var isAux = IsAuxNodeName(srcChild.name);
                        var hasPrimaryTex = File.Exists(AbsFromAsset($"{packageDir}/{canonical}_albedo.png"));
                        for (var mIdx = 0; mIdx < srcMats.Length; mIdx++)
                        {
                            var sm = srcMats[mIdx];
                            var isSemantic = sm != null && sm.name.StartsWith("SEM_", StringComparison.OrdinalIgnoreCase);
                            var isKitMat = sm != null && sm.name.StartsWith("kit_", StringComparison.OrdinalIgnoreCase);
                            if ((isAux || isKitMat) && !isSemantic)
                            {
                                mapped[mIdx] = EnsureAuxMaterial(packageDir, canonical, sm, matCache);
                            }
                            else if (!isSemantic && hasPrimaryTex)
                            {
                                var rtMat = EnsureRuntimeMaterial(packageDir, canonical, out _);
                                mapped[mIdx] = rtMat != null ? rtMat : EnsureHighPolySemanticMaterial(packageDir, canonical, sm, matCache);
                            }
                            else
                            {
                                mapped[mIdx] = EnsureHighPolySemanticMaterial(packageDir, canonical, sm, matCache);
                            }
                        }
                    }
                    dstMr.sharedMaterials = mapped;
                }

                CloneHighPolyHierarchy(srcChild, dstChild.transform, packageDir, canonical, matCache);
            }
        }

        static Material EnsureHighPolySemanticMaterial(
            string packageDir,
            string canonical,
            Material srcMat,
            Dictionary<Material, Material> cache)
        {
            if (srcMat != null && cache.TryGetValue(srcMat, out var cached) && cached != null)
            {
                return cached;
            }

            var matFolder = $"{packageDir}/Materials";
            EnsureAssetFolder(matFolder);
            var rawName = srcMat != null ? srcMat.name : "sem_default";
            var stripped = DupSuffixRegex.Replace(rawName.Trim(), "");
            var sb = new StringBuilder(stripped.Length);
            foreach (var ch in stripped)
            {
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            }
            var safeName = DupSuffixRegex.Replace(sb.ToString().Trim('_'), "");
            if (string.IsNullOrEmpty(safeName))
            {
                safeName = "sem_" + cache.Count;
            }

            var matPath = $"{matFolder}/{canonical}_{safeName}.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            var shader = Shader.Find(DefaultRuntimeShader);
            if (mat == null)
            {
                mat = new Material(shader) { name = $"{canonical}_{safeName}" };
                AssetDatabase.CreateAsset(mat, matPath);
                mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            }
            else if (shader != null && mat.shader != shader)
            {
                mat.shader = shader;
            }

            mat.enableInstancing = true;
            var baseCol = Color.white;
            var metallic = 0.08f;
            var smoothness = 0.55f;
            var emitCol = Color.black;

            if (srcMat != null)
            {
                if (srcMat.HasProperty("_BaseColor")) baseCol = srcMat.GetColor("_BaseColor");
                else if (srcMat.HasProperty("_Color")) baseCol = srcMat.GetColor("_Color");
                if (srcMat.HasProperty("_Metallic")) metallic = srcMat.GetFloat("_Metallic");
                if (srcMat.HasProperty("_Smoothness")) smoothness = srcMat.GetFloat("_Smoothness");
                else if (srcMat.HasProperty("_Glossiness")) smoothness = srcMat.GetFloat("_Glossiness");
                if (srcMat.HasProperty("_EmissionColor")) emitCol = srcMat.GetColor("_EmissionColor");
            }

            // 对齐 7 槽纯净语义 PBR 色板（防止 FBX 导回 Principled 金属/粗糙/自发光强度丢失）
            var lowName = safeName.ToLowerInvariant();
            if (lowName.Contains("armor_white"))
            {
                baseCol = new Color(0.82f, 0.84f, 0.86f, 1f);
                metallic = 0.06f;
                smoothness = 0.58f;
            }
            else if (lowName.Contains("armor_gray"))
            {
                baseCol = new Color(0.54f, 0.57f, 0.61f, 1f);
                metallic = 0.14f;
                smoothness = 0.55f;
            }
            else if (lowName.Contains("frame_dark"))
            {
                baseCol = new Color(0.10f, 0.11f, 0.13f, 1f);
                metallic = 0.45f;
                smoothness = 0.52f;
            }
            else if (lowName.Contains("metal_gunmetal"))
            {
                baseCol = new Color(0.27f, 0.29f, 0.33f, 1f);
                metallic = 0.72f;
                smoothness = 0.65f;
            }
            else if (lowName.Contains("accent_orange"))
            {
                baseCol = new Color(0.76f, 0.31f, 0.10f, 1f);
                metallic = 0.15f;
                smoothness = 0.62f;
            }
            else if (lowName.Contains("metal_champagne"))
            {
                baseCol = new Color(0.66f, 0.57f, 0.41f, 1f);
                metallic = 0.72f;
                smoothness = 0.66f;
            }
            else if (lowName.Contains("emissive") || lowName.Contains("cyan"))
            {
                baseCol = new Color(0.06f, 0.16f, 0.22f, 1f);
                metallic = 0.10f;
                smoothness = 0.75f;
                if (emitCol.maxColorComponent <= 0.01f)
                {
                    emitCol = new Color(0.16f, 0.84f, 1.0f, 1f);
                }
            }

            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", baseCol);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", baseCol);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", metallic);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);

            if (emitCol.maxColorComponent > 0.01f)
            {
                if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", emitCol);
                mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
                mat.EnableKeyword("_EMISSION");
            }
            else
            {
                mat.DisableKeyword("_EMISSION");
            }

            EditorUtility.SetDirty(mat);
            if (srcMat != null)
            {
                cache[srcMat] = mat;
            }
            return mat;
        }

        static bool TryBakePackageCore(string packageDir, string canonical, bool allowPreviewRoot, bool saveAssets, out GameObject prefab, out string error)
        {
            prefab = null;
            error = null;
            packageDir = (packageDir ?? "").Replace('\\', '/').TrimEnd('/');
            canonical = (canonical ?? "").Trim();
            if (string.IsNullOrEmpty(packageDir) || string.IsNullOrEmpty(canonical))
            {
                error = "packageDir / canonical 为空。";
                return false;
            }

            var inRaw = packageDir.StartsWith(RawPrefix, StringComparison.OrdinalIgnoreCase);
            var inPreview = allowPreviewRoot && packageDir.StartsWith(PreviewStepRootPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            if (!inRaw && !inPreview)
            {
                error = "整包必须在 Assets/GameRes/Raw/ 下。";
                return false;
            }

            // YooAsset AddressByFileName：{canonical}.fbx 与 {canonical}.prefab 会撞同一 address。
            // 母带必须叫 {canonical}_src.*，成品 Prefab 独占 {canonical}。
            EnsureMotherUsesSrcSuffix(packageDir, canonical);

            if (!TryFindSourceModel(packageDir, canonical, out var modelPath))
            {
                error = $"整包内找不到母带模型（{canonical}_src.fbx/.obj）。";
                return false;
            }

            var modelGo = AssetDatabase.LoadAssetAtPath<GameObject>(modelPath);
            var validMeshCount = CountValidMeshes(modelGo);
            Mesh singleMesh = null;
            if (validMeshCount <= 1)
            {
                singleMesh = FindPrimaryMesh(modelGo, modelPath, canonical);
                if (singleMesh == null)
                {
                    foreach (var a in AssetDatabase.LoadAllAssetsAtPath(modelPath))
                    {
                        if (a is Mesh m)
                        {
                            singleMesh = m;
                            break;
                        }
                    }
                }

                if (singleMesh == null)
                {
                    error = $"母带无 Mesh：{modelPath}";
                    return false;
                }
            }

            EnsureAssetFolder(packageDir);
            var mat = EnsureRuntimeMaterial(packageDir, canonical, out var matError);
            if (mat == null)
            {
                error = matError ?? "无法创建 runtime 材质。";
                return false;
            }

            var prefabPath = $"{packageDir}/{canonical}.prefab";
            var go = new GameObject(canonical);
            try
            {
                if (validMeshCount > 1 && modelGo != null)
                {
                    var auxMatCache = new Dictionary<Material, Material>();
                    var rootMf = modelGo.GetComponent<MeshFilter>();
                    if (rootMf != null && rootMf.sharedMesh != null)
                    {
                        var rootPartName = CleanRootPartName(rootMf);
                        var rootPartGo = new GameObject(rootPartName);
                        rootPartGo.transform.SetParent(go.transform, false);
                        rootPartGo.transform.localPosition = Vector3.zero;
                        rootPartGo.transform.localRotation = Quaternion.identity;
                        rootPartGo.transform.localScale = Vector3.one;
                        CopyMeshAndMaterials(modelGo, rootPartGo, packageDir, canonical, mat, auxMatCache);
                        CloneHierarchyToPrefab(modelGo.transform, rootPartGo.transform, packageDir, canonical, mat, auxMatCache);
                    }
                    else
                    {
                        CloneHierarchyToPrefab(modelGo.transform, go.transform, packageDir, canonical, mat, auxMatCache);
                    }
                }
                else
                {
                    go.AddComponent<MeshFilter>().sharedMesh = singleMesh;
                    go.AddComponent<MeshRenderer>().sharedMaterial = mat;
                    CopySocketsToPrefabRoot(modelGo, go.transform);
                }

                prefab = PrefabUtility.SaveAsPrefabAsset(go, prefabPath);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }

            if (prefab == null)
            {
                error = $"SaveAsPrefabAsset 失败：{prefabPath}";
                return false;
            }

            if (saveAssets)
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            }
            return prefab != null;
        }

        /// <summary>扫描 Raw 下已知域的整包子目录，凡有母带就重烘 Prefab。不扣积分。</summary>
        public static int BakeAllPackages(out string log)
        {
            var ok = 0;
            var fail = 0;
            var sb = new StringBuilder();
            foreach (var root in PackageRoots)
            {
                var abs = AbsFromAsset(root);
                if (!Directory.Exists(abs))
                {
                    continue;
                }

                foreach (var sub in Directory.GetDirectories(abs))
                {
                    var canonical = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(canonical) ||
                        canonical.EndsWith(".fbm", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var packageDir = (root + "/" + canonical).Replace('\\', '/');
                    if (!TryFindSourceModel(packageDir, canonical, out _))
                    {
                        continue;
                    }

                    if (TryBakePackage(packageDir, canonical, out _, out var err))
                    {
                        ok++;
                        sb.AppendLine("OK  " + packageDir);
                    }
                    else
                    {
                        fail++;
                        sb.AppendLine("FAIL " + packageDir + " — " + err);
                    }
                }
            }

            log = $"重烘完成：成功 {ok}，失败 {fail}。\n" + sb;
            return ok;
        }

        /// <summary>单包重烘（设置页/器官页按钮）。</summary>
        public static bool TryBakeOne(string packageDir, string canonical, out string log)
        {
            if (TryBakePackage(packageDir, canonical, out var prefab, out var err))
            {
                log = $"已烘焙 Prefab：{AssetDatabase.GetAssetPath(prefab)}（材质 {canonical}{RuntimeMatSuffix}.mat）";
                return true;
            }

            log = err ?? "烘焙失败。";
            return false;
        }

        public static string RuntimeMatAssetPath(string packageDir, string canonical) =>
            $"{packageDir.TrimEnd('/')}/{canonical}{RuntimeMatSuffix}.mat";

        public static string PrefabAssetPath(string packageDir, string canonical) =>
            $"{packageDir.TrimEnd('/')}/{canonical}.prefab";

        /// <summary>母带模型路径（Address 必须是 {canonical}_src，避免与 Prefab 撞名）。</summary>
        public static string MotherModelAssetPath(string packageDir, string canonical, string ext = ".fbx") =>
            $"{packageDir.TrimEnd('/')}/{canonical}_src{ext}";

        /// <summary>若存在与 Prefab 同地址的 <c>{canonical}.fbx/.obj</c>，改名为 <c>{canonical}_src.*</c>。</summary>
        public static bool EnsureMotherUsesSrcSuffix(string packageDir, string canonical)
        {
            packageDir = (packageDir ?? "").Replace('\\', '/').TrimEnd('/');
            canonical = (canonical ?? "").Trim();
            if (string.IsNullOrEmpty(packageDir) || string.IsNullOrEmpty(canonical))
            {
                return false;
            }

            var moved = false;
            foreach (var ext in new[] { ".fbx", ".obj" })
            {
                var bare = $"{packageDir}/{canonical}{ext}";
                var src = $"{packageDir}/{canonical}_src{ext}";
                if (!File.Exists(AbsFromAsset(bare)))
                {
                    continue;
                }

                if (File.Exists(AbsFromAsset(src)))
                {
                    // 已有 _src：删掉会撞 Address 的裸名母带（保留 _src）
                    AssetDatabase.DeleteAsset(bare);
                    moved = true;
                    continue;
                }

                var err = AssetDatabase.MoveAsset(bare, src);
                if (!string.IsNullOrEmpty(err))
                {
                    Debug.LogError($"[FeatureArtGamePrefabBaker] 母带改名失败 {bare} → {src}：{err}");
                    continue;
                }

                moved = true;
            }

            if (moved)
            {
                AssetDatabase.Refresh();
            }

            return moved;
        }

        /// <summary>批处理：所有整包母带改成 _src 后缀并重烘（修 Address 撞名）。</summary>
        public static int FixAddressCollisionsAndBake(out string log)
        {
            var renamed = 0;
            foreach (var root in PackageRoots)
            {
                var abs = AbsFromAsset(root);
                if (!Directory.Exists(abs))
                {
                    continue;
                }

                foreach (var sub in Directory.GetDirectories(abs))
                {
                    var canonical = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(canonical))
                    {
                        continue;
                    }

                    var packageDir = (root + "/" + canonical).Replace('\\', '/');
                    if (EnsureMotherUsesSrcSuffix(packageDir, canonical))
                    {
                        renamed++;
                    }
                }
            }

            var baked = BakeAllPackages(out var bakeLog);
            log = $"母带改名包数={renamed}；随后重烘：\n{bakeLog}";
            return baked;
        }

        static bool TryFindSourceModel(string packageDir, string canonical, out string modelPath)
        {
            foreach (var candidate in new[]
                     {
                         $"{packageDir}/{canonical}_src.fbx",
                         $"{packageDir}/{canonical}_src.obj",
                         // 兼容未改名旧包；调用方应先 EnsureMotherUsesSrcSuffix
                         $"{packageDir}/{canonical}.fbx",
                         $"{packageDir}/{canonical}.obj",
                     })
            {
                if (File.Exists(AbsFromAsset(candidate)))
                {
                    modelPath = candidate;
                    return true;
                }
            }

            modelPath = null;
            return false;
        }

        /// <summary>story-018 S5③：整包内找“唯一”一个既非 <c>{canonical}.*</c> 也非 <c>{canonical}_src.*</c>
        /// 的 .fbx/.obj（例如人手拖入的哈希文件名，如 180cf87f….obj）。0 个或多于 1 个都返回 false，
        /// 交给调用方判 FAIL，禁止瞎猜改名。</summary>
        public static bool TryFindSoleUnknownModel(string packageDir, string canonical, out string modelAssetPath, out string error)
        {
            modelAssetPath = null;
            error = null;
            packageDir = (packageDir ?? "").Replace('\\', '/').TrimEnd('/');
            canonical = (canonical ?? "").Trim();
            var dir = AbsFromAsset(packageDir);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                error = "整包目录不存在。";
                return false;
            }

            var candidates = new List<string>();
            foreach (var pattern in new[] { "*.fbx", "*.obj" })
            {
                foreach (var path in Directory.GetFiles(dir, pattern))
                {
                    var name = Path.GetFileNameWithoutExtension(path) ?? "";
                    if (string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, canonical + "_src", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    candidates.Add(path);
                }
            }

            if (candidates.Count != 1)
            {
                error = candidates.Count == 0 ? "找不到母带模型。" : "多个未归类模型，无法判定唯一母带，不猜。";
                return false;
            }

            modelAssetPath = packageDir + "/" + Path.GetFileName(candidates[0]);
            return true;
        }

        static Material EnsureRuntimeMaterial(string packageDir, string canonical, out string error)
        {
            error = null;
            var matPath = RuntimeMatAssetPath(packageDir, canonical);
            var existing = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (existing != null)
            {
                ApplyDefaultRuntimeLook(existing, packageDir, canonical);
                return existing;
            }

            var shader = Shader.Find(DefaultRuntimeShader);
            if (shader == null)
            {
                error = $"找不到着色器 {DefaultRuntimeShader}。";
                return null;
            }

            var mat = new Material(shader) { name = canonical + RuntimeMatSuffix };
            AssetDatabase.CreateAsset(mat, matPath);
            mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            ApplyDefaultRuntimeLook(mat, packageDir, canonical);
            return mat;
        }

        static void ApplyDefaultRuntimeLook(Material mat, string packageDir, string canonical)
        {
            if (mat == null)
            {
                return;
            }

            var shader = Shader.Find(DefaultRuntimeShader);
            if (shader != null && mat.shader != shader)
            {
                mat.shader = shader;
            }

            mat.color = Color.white;
            mat.enableInstancing = true;
            FeatureArtHunyuanGenerate.PaintPackageStandardMaps(mat, packageDir, canonical);
            EditorUtility.SetDirty(mat);
        }

        static int CountValidMeshes(GameObject go)
        {
            if (go == null)
            {
                return 0;
            }

            var count = 0;
            foreach (var mf in go.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf != null && mf.sharedMesh != null)
                {
                    count++;
                }
            }

            return count;
        }

        static bool IsPrimaryPackageMaterial(string matName, string nodeName, string canonical)
        {
            var m = DupSuffixRegex.Replace((matName ?? "").Trim().ToLowerInvariant(), "");
            var n = (nodeName ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(m))
            {
                return false;
            }

            // 铁律：剥离 .001/_001 后若以 aux_ 或 kit_ 开头，无条件判为辅材，绝不混为主材质
            if (m.StartsWith("aux_", StringComparison.Ordinal) || m.StartsWith("kit_", StringComparison.Ordinal))
            {
                return false;
            }

            // 先排除明确的独立辅件子节点（防止轮子/腿段等子节点材质恰好包含 primary 时误绑主材质）
            foreach (var nodePrefix in AuxNodePrefixes)
            {
                if (n.StartsWith(nodePrefix, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            var c = (canonical ?? "").Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(c))
            {
                // 优先精确识别主壳材质（如 mch_player_wheeled_base_primary / PocV2_Primary），绝不能被 canonical 自带的 "wheel" 或子串 "rim" 误伤
                if (m == c || m == c + "_primary" || m == c + "_runtime" || m.StartsWith(c + "_primary", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (m == "primary" || m.EndsWith("_primary", StringComparison.Ordinal))
            {
                return true;
            }

            var mRemainder = (!string.IsNullOrEmpty(c) && m.StartsWith(c, StringComparison.Ordinal))
                ? m.Substring(c.Length)
                : m;
            foreach (var auxKw in new[] { "kit_", "mat_hardware", "mat_uplink", "wheel", "fender", "track", "suspend", "uplink", "ochre", "emissive", "aux_" })
            {
                if (mRemainder.Contains(auxKw))
                {
                    return false;
                }
            }

            // 短词 rim/pad 改为整词 token 匹配，杜绝误杀 "primary" 等含子串的词
            var tokens = mRemainder.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok in tokens)
            {
                if (tok == "rim" || tok == "pad")
                {
                    return false;
                }
            }

            return m.Contains("tripo") || m.Contains("hull") || m.Contains("turret") || m.Contains("primary") || n == "p_hull";
        }

        static Material EnsureAuxMaterial(string packageDir, string canonical, Material srcMat, Dictionary<Material, Material> cache)
        {
            if (srcMat != null && cache.TryGetValue(srcMat, out var cached) && cached != null)
            {
                return cached;
            }

            var matFolder = $"{packageDir}/Materials";
            EnsureAssetFolder(matFolder);

            var rawName = srcMat != null ? srcMat.name : "aux";
            // 剥离 Blender 导出时残留的 .001 / _001 后缀，保证复用同一个稳定材质名
            var strippedName = DupSuffixRegex.Replace(rawName.Trim(), "");
            var sb = new StringBuilder(strippedName.Length);
            foreach (var ch in strippedName)
            {
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            }

            var safeName = DupSuffixRegex.Replace(sb.ToString().Trim('_'), "");
            if (string.IsNullOrEmpty(safeName))
            {
                safeName = "aux_" + cache.Count;
            }

            var matPath = $"{matFolder}/{canonical}_{safeName}.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            var isTrackBelt = safeName.IndexOf("track_belt", StringComparison.OrdinalIgnoreCase) >= 0;
            var preferredShaderName = isTrackBelt
                ? BinGames.Presentation.PresentationMaterials.TrackScrollShader
                : DefaultRuntimeShader;
            var shader = Shader.Find(preferredShaderName) ?? Shader.Find(DefaultRuntimeShader);
            if (mat == null)
            {
                if (shader == null)
                {
                    Debug.LogError($"[FeatureArtGamePrefabBaker] 找不到着色器 {preferredShaderName} / {DefaultRuntimeShader}，无法创建辅材 {matPath}");
                    return null;
                }

                mat = new Material(shader) { name = $"{canonical}_{safeName}" };
                AssetDatabase.CreateAsset(mat, matPath);
                mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            }
            else if (shader != null && mat.shader != shader)
            {
                mat.shader = shader;
            }

            mat.enableInstancing = true;
            // 优先匹配磁盘上的 {canonical}_{safeName}_* / kit_* 全套 URP 贴图（Albedo + Normal + MetallicSmoothness + AO + Emission）
            var boundDiskTextures = TryBindAuxDiskTextures(mat, packageDir, canonical, safeName);
            if (!boundDiskTextures && srcMat != null)
            {
                var baseCol = srcMat.HasProperty("_BaseColor") ? srcMat.GetColor("_BaseColor")
                    : (srcMat.HasProperty("_Color") ? srcMat.GetColor("_Color") : Color.white);
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", baseCol);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", baseCol);

                var mainTex = srcMat.HasProperty("_BaseMap") ? srcMat.GetTexture("_BaseMap")
                    : (srcMat.HasProperty("_MainTex") ? srcMat.GetTexture("_MainTex") : null);
                var bumpTex = srcMat.HasProperty("_BumpMap") ? srcMat.GetTexture("_BumpMap") : null;
                var msTex = srcMat.HasProperty("_MetallicGlossMap") ? srcMat.GetTexture("_MetallicGlossMap") : null;
                var aoTex = srcMat.HasProperty("_OcclusionMap") ? srcMat.GetTexture("_OcclusionMap") : null;
                var emitTex = srcMat.HasProperty("_EmissionMap") ? srcMat.GetTexture("_EmissionMap") : null;

                var sm = srcMat.HasProperty("_Smoothness") ? srcMat.GetFloat("_Smoothness")
                    : (srcMat.HasProperty("_Glossiness") ? srcMat.GetFloat("_Glossiness") : 0.35f);

                FeatureArtHunyuanGenerate.ApplyTextureSetToMaterial(mat, mainTex, bumpTex, msTex, aoTex, emitTex, fallbackSmoothness: sm);

                if (msTex == null && srcMat.HasProperty("_Metallic") && mat.HasProperty("_Metallic"))
                {
                    mat.SetFloat("_Metallic", srcMat.GetFloat("_Metallic"));
                }

                if (emitTex == null)
                {
                    var emitCol = srcMat.HasProperty("_EmissionColor") ? srcMat.GetColor("_EmissionColor") : Color.black;
                    if (emitCol.maxColorComponent > 0.01f)
                    {
                        if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", emitCol);
                        mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
                        mat.EnableKeyword("_EMISSION");
                    }
                }
            }

            if (isTrackBelt)
            {
                if (mat.HasProperty(BinGames.Presentation.PresentationMaterials.TrackScrollPropId))
                {
                    mat.SetFloat(BinGames.Presentation.PresentationMaterials.TrackScrollPropId, 0f);
                }

                // UrpTrackScrollLit 无条件采样 PBR 贴图而不声明 URP Lit 关键字；清除多余关键字保持 .mat YAML 零 InvalidKeywords
                if (mat.shader != null && string.Equals(mat.shader.name, BinGames.Presentation.PresentationMaterials.TrackScrollShader, StringComparison.Ordinal))
                {
                    mat.DisableKeyword("_NORMALMAP");
                    mat.DisableKeyword("_METALLICGLOSSMAP");
                    mat.DisableKeyword("_METALLICSPECGLOSSMAP");
                    mat.DisableKeyword("_OCCLUSIONMAP");
                    mat.DisableKeyword("_EMISSION");
                }

                ApplyRigTrackSplineToMaterial(mat, packageDir, canonical, safeName);
                EnsureMaterialTexturesRepeat(mat);
            }

            EditorUtility.SetDirty(mat);
            if (srcMat != null)
            {
                cache[srcMat] = mat;
            }

            return mat;
        }

        [Serializable]
        sealed class RigTrackSplineData
        {
            public int motion_mode;
            public float tile_length_m;
            public float perimeter_m;
            public int link_count;
            public int repeat_links;
            public float[] c0;
            public float[] c1;
            public float[] c2;
            public float[] c3;
            public float[] out_theta;
            public float[] s0;
            public float[] s1;
        }

        [Serializable]
        sealed class RigTrackSplineFile
        {
            public RigTrackSplineData track_spline;
        }

        static void ApplyRigTrackSplineToMaterial(Material mat, string packageDir, string canonical, string safeMatName)
        {
            if (mat == null || string.IsNullOrEmpty(packageDir) || string.IsNullOrEmpty(canonical))
            {
                return;
            }

            var spline = TryLoadRigTrackSpline(packageDir, canonical, safeMatName);
            var validSpline = spline != null
                && spline.motion_mode == 1
                && HasVec4(spline.c0) && HasVec4(spline.c1) && HasVec4(spline.c2) && HasVec4(spline.c3)
                && HasVec4(spline.out_theta) && HasVec4(spline.s0) && HasVec4(spline.s1)
                && spline.s1[3] > 0.05f;

            if (validSpline)
            {
                if (mat.HasProperty("_TrackMotionMode")) mat.SetFloat("_TrackMotionMode", 1f);
                if (mat.HasProperty("_TrackTileLength"))
                {
                    var tileLen = spline.tile_length_m > 0.01f ? spline.tile_length_m : 0.36f;
                    mat.SetFloat("_TrackTileLength", tileLen);
                }

                if (mat.HasProperty("_TrackLoopC0")) mat.SetVector("_TrackLoopC0", ToVec4(spline.c0));
                if (mat.HasProperty("_TrackLoopC1")) mat.SetVector("_TrackLoopC1", ToVec4(spline.c1));
                if (mat.HasProperty("_TrackLoopC2")) mat.SetVector("_TrackLoopC2", ToVec4(spline.c2));
                if (mat.HasProperty("_TrackLoopC3")) mat.SetVector("_TrackLoopC3", ToVec4(spline.c3));
                if (mat.HasProperty("_TrackLoopOutTheta")) mat.SetVector("_TrackLoopOutTheta", ToVec4(spline.out_theta));
                if (mat.HasProperty("_TrackLoopS0")) mat.SetVector("_TrackLoopS0", ToVec4(spline.s0));
                if (mat.HasProperty("_TrackLoopS1")) mat.SetVector("_TrackLoopS1", ToVec4(spline.s1));
            }
            else
            {
                if (mat.HasProperty("_TrackMotionMode")) mat.SetFloat("_TrackMotionMode", 0f);
                if (spline != null && spline.tile_length_m > 0.01f && mat.HasProperty("_TrackTileLength"))
                {
                    mat.SetFloat("_TrackTileLength", spline.tile_length_m);
                }

                if (mat.HasProperty("_TrackLoopC0")) mat.SetVector("_TrackLoopC0", Vector4.zero);
                if (mat.HasProperty("_TrackLoopC1")) mat.SetVector("_TrackLoopC1", Vector4.zero);
                if (mat.HasProperty("_TrackLoopC2")) mat.SetVector("_TrackLoopC2", Vector4.zero);
                if (mat.HasProperty("_TrackLoopC3")) mat.SetVector("_TrackLoopC3", Vector4.zero);
                if (mat.HasProperty("_TrackLoopOutTheta")) mat.SetVector("_TrackLoopOutTheta", Vector4.zero);
                if (mat.HasProperty("_TrackLoopS0")) mat.SetVector("_TrackLoopS0", Vector4.zero);
                if (mat.HasProperty("_TrackLoopS1")) mat.SetVector("_TrackLoopS1", Vector4.zero);
            }
        }

        static RigTrackSplineData TryLoadRigTrackSpline(string packageDir, string canonical, string safeMatName)
        {
            var rigAssetPath = $"{packageDir.TrimEnd('/')}/{canonical}_rig.json";
            var rigAbs = AbsFromAsset(rigAssetPath);
            if (!File.Exists(rigAbs))
            {
                return null;
            }

            try
            {
                var raw = File.ReadAllText(rigAbs, Encoding.UTF8);
                if (string.IsNullOrEmpty(raw))
                {
                    return null;
                }

                // 优先检查可选按材质名覆盖表 "track_splines_by_material": { "<safeMatName>": { ... } }
                if (!string.IsNullOrEmpty(safeMatName) && raw.IndexOf("\"track_splines_by_material\"", StringComparison.Ordinal) >= 0)
                {
                    var mapJson = ExtractNamedJsonObject(raw, "track_splines_by_material");
                    if (!string.IsNullOrEmpty(mapJson))
                    {
                        var perMatJson = ExtractNamedJsonObject(mapJson, safeMatName);
                        if (!string.IsNullOrEmpty(perMatJson))
                        {
                            var perMat = JsonUtility.FromJson<RigTrackSplineData>(perMatJson);
                            if (perMat != null && (perMat.motion_mode != 0 || perMat.tile_length_m > 0f))
                            {
                                return perMat;
                            }
                        }
                    }
                }

                var parsed = JsonUtility.FromJson<RigTrackSplineFile>(raw);
                return parsed != null ? parsed.track_spline : null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FeatureArtGamePrefabBaker] 解析 {rigAssetPath} 中的 track_spline 失败：{ex.Message}");
                return null;
            }
        }

        static string ExtractNamedJsonObject(string json, string key)
        {
            var token = $"\"{key}\"";
            var idx = json.IndexOf(token, StringComparison.Ordinal);
            if (idx < 0) return null;
            var colon = json.IndexOf(':', idx + token.Length);
            if (colon < 0) return null;
            var start = json.IndexOf('{', colon + 1);
            if (start < 0) return null;

            var depth = 0;
            var inStr = false;
            var esc = false;
            for (var i = start; i < json.Length; i++)
            {
                var ch = json[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (ch == '\\') esc = true;
                    else if (ch == '"') inStr = false;
                    continue;
                }

                if (ch == '"') inStr = true;
                else if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return json.Substring(start, i - start + 1);
                    }
                }
            }

            return null;
        }

        static bool HasVec4(float[] arr) => arr != null && arr.Length == 4;

        static Vector4 ToVec4(float[] arr) => new Vector4(arr[0], arr[1], arr[2], arr[3]);

        static void EnsureMaterialTexturesRepeat(Material mat)
        {
            if (mat == null)
            {
                return;
            }

            var propNames = new[] { "_BaseMap", "_MainTex", "_BumpMap", "_MetallicGlossMap", "_OcclusionMap", "_EmissionMap" };
            var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in propNames)
            {
                if (!mat.HasProperty(prop))
                {
                    continue;
                }

                var tex = mat.GetTexture(prop);
                if (tex == null)
                {
                    continue;
                }

                var path = AssetDatabase.GetAssetPath(tex);
                if (string.IsNullOrEmpty(path) || !visitedPaths.Add(path))
                {
                    continue;
                }

                var ti = AssetImporter.GetAtPath(path) as TextureImporter;
                if (ti != null && ti.wrapMode != TextureWrapMode.Repeat)
                {
                    ti.wrapMode = TextureWrapMode.Repeat;
                    ti.SaveAndReimport();
                }
            }
        }

        static bool TryBindAuxDiskTextures(Material mat, string packageDir, string canonical, string baseMatName)
        {
            if (mat == null || string.IsNullOrEmpty(packageDir) || string.IsNullOrEmpty(baseMatName))
            {
                return false;
            }

            FeatureArtHunyuanGenerate.ImportMapAssets(packageDir, canonical);

            var prefixes = new List<string>();
            void AddCandidate(string p)
            {
                if (!string.IsNullOrEmpty(p) && !prefixes.Contains(p))
                {
                    prefixes.Add(p);
                }
            }

            AddCandidate($"{canonical}_{baseMatName}");
            AddCandidate(baseMatName);
            if (baseMatName.StartsWith("kit_kit_", StringComparison.OrdinalIgnoreCase))
            {
                var singleKit = "kit_" + baseMatName.Substring("kit_kit_".Length);
                AddCandidate($"{canonical}_{singleKit}");
                AddCandidate(singleKit);
            }
            else if (baseMatName.StartsWith("kit_", StringComparison.OrdinalIgnoreCase))
            {
                var doubleKit = "kit_" + baseMatName;
                AddCandidate($"{canonical}_{doubleKit}");
                AddCandidate(doubleKit);
            }

            foreach (var pfx in prefixes)
            {
                var albedo = FeatureArtHunyuanGenerate.FindMap(packageDir, pfx, isAlbedo: true, ignoreAuxKitPrefix: false, "texture_pbr", "albedo", "diffuse", "basecolor", "base_color", "texture");
                var normal = FeatureArtHunyuanGenerate.FindMap(packageDir, pfx, isAlbedo: false, ignoreAuxKitPrefix: false, "normal", "nor");
                var packedMs = FeatureArtHunyuanGenerate.FindMap(packageDir, pfx, isAlbedo: false, ignoreAuxKitPrefix: false, "metallic_smoothness");
                var ao = FeatureArtHunyuanGenerate.FindMap(packageDir, pfx, isAlbedo: false, ignoreAuxKitPrefix: false, "_ao", "occlusion");
                var emission = FeatureArtHunyuanGenerate.FindMap(packageDir, pfx, isAlbedo: false, ignoreAuxKitPrefix: false, "emission", "emissive", "emit");

                if (albedo != null || normal != null || packedMs != null || ao != null || emission != null)
                {
                    FeatureArtHunyuanGenerate.ApplyTextureSetToMaterial(mat, albedo, normal, packedMs, ao, emission, fallbackSmoothness: 0.30f);
                    return true;
                }
            }

            return false;
        }

        static string CleanRootPartName(MeshFilter mf)
        {
            var meshName = mf != null && mf.sharedMesh != null ? (mf.sharedMesh.name ?? "").Trim() : "";
            if (meshName.EndsWith("_mesh", StringComparison.OrdinalIgnoreCase))
            {
                meshName = meshName.Substring(0, meshName.Length - 5);
            }

            return !string.IsNullOrEmpty(meshName) ? meshName : "p_root";
        }

        static void CopyMeshAndMaterials(
            GameObject src,
            GameObject dst,
            string packageDir,
            string canonical,
            Material primaryMat,
            Dictionary<Material, Material> auxCache)
        {
            var srcMf = src.GetComponent<MeshFilter>();
            var srcMr = src.GetComponent<MeshRenderer>();
            if (srcMf == null || srcMf.sharedMesh == null)
            {
                return;
            }

            dst.AddComponent<MeshFilter>().sharedMesh = srcMf.sharedMesh;
            var dstMr = dst.AddComponent<MeshRenderer>();
            var srcMats = srcMr != null ? srcMr.sharedMaterials : Array.Empty<Material>();
            if (srcMats == null || srcMats.Length == 0)
            {
                dstMr.sharedMaterial = primaryMat;
                return;
            }

            var mapped = new Material[srcMats.Length];
            for (var mIdx = 0; mIdx < srcMats.Length; mIdx++)
            {
                var sm = srcMats[mIdx];
                mapped[mIdx] = (sm == null || IsPrimaryPackageMaterial(sm.name, src.name, canonical))
                    ? primaryMat
                    : EnsureAuxMaterial(packageDir, canonical, sm, auxCache);
            }

            dstMr.sharedMaterials = mapped;
        }

        static void CloneHierarchyToPrefab(
            Transform srcParent,
            Transform dstParent,
            string packageDir,
            string canonical,
            Material primaryMat,
            Dictionary<Material, Material> auxCache)
        {
            if (srcParent == null || dstParent == null)
            {
                return;
            }

            for (var i = 0; i < srcParent.childCount; i++)
            {
                var srcChild = srcParent.GetChild(i);
                var dstChild = new GameObject(srcChild.name);
                dstChild.transform.SetParent(dstParent, false);
                dstChild.transform.localPosition = srcChild.localPosition;
                dstChild.transform.localRotation = srcChild.localRotation;
                dstChild.transform.localScale = srcChild.localScale;

                CopyMeshAndMaterials(srcChild.gameObject, dstChild, packageDir, canonical, primaryMat, auxCache);

                CloneHierarchyToPrefab(srcChild, dstChild.transform, packageDir, canonical, primaryMat, auxCache);
            }
        }

        static Mesh FindPrimaryMesh(GameObject go, string modelPath, string canonical)
        {
            if (go == null)
            {
                return null;
            }

            var filters = go.GetComponentsInChildren<MeshFilter>(true);
            Mesh primary = null;
            var nonNullCount = 0;
            foreach (var mf in filters)
            {
                if (mf == null || mf.sharedMesh == null)
                {
                    continue;
                }

                nonNullCount++;
                if (primary == null)
                {
                    primary = mf.sharedMesh;
                }

                if (!string.IsNullOrEmpty(canonical) &&
                    (string.Equals(mf.gameObject.name, canonical, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(mf.sharedMesh.name, canonical, StringComparison.OrdinalIgnoreCase)))
                {
                    primary = mf.sharedMesh;
                }
            }

            if (filters.Length > 1 || nonNullCount > 1)
            {
                Debug.LogWarning(
                    $"[FeatureArtGamePrefabBaker] 母带 {modelPath} 含多个 MeshFilter（组件={filters.Length}，有效网格={nonNullCount}），" +
                    $"将使用主 Mesh：{(primary != null ? primary.name : "null")}");
            }

            return primary;
        }

        static void CopySocketsToPrefabRoot(GameObject modelGo, Transform prefabRoot)
        {
            if (modelGo == null || prefabRoot == null)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in modelGo.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || t == modelGo.transform ||
                    !t.name.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!seen.Add(t.name))
                {
                    Debug.LogWarning($"[FeatureArtGamePrefabBaker] 发现重复挂点名称 {t.name}，已跳过重复项。");
                    continue;
                }

                var pos = t.localPosition;
                var rot = t.localRotation;
                var scale = t.localScale;
                var cur = t.parent;
                while (cur != null && cur != modelGo.transform)
                {
                    pos = cur.localPosition + cur.localRotation * Vector3.Scale(cur.localScale, pos);
                    rot = cur.localRotation * rot;
                    scale = Vector3.Scale(cur.localScale, scale);
                    cur = cur.parent;
                }

                var socket = new GameObject(t.name);
                socket.transform.SetParent(prefabRoot, false);
                socket.transform.localPosition = pos;
                socket.transform.localRotation = rot;
                socket.transform.localScale = scale;
            }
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
            assetPath = (assetPath ?? "").Replace('\\', '/');
            if (assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                var project = Directory.GetParent(Application.dataPath)?.FullName ?? "";
                return Path.GetFullPath(Path.Combine(project, assetPath));
            }

            return Path.GetFullPath(assetPath);
        }
    }
}
