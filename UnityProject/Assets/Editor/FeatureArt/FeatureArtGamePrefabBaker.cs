using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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

        /// <summary>story-018：改 internal 供 <see cref="FeatureArtPackageIngest"/> 判定选中目录是否为合法整包根的直接子文件夹。</summary>
        internal static IEnumerable<string> PackageRoots => FeatureArtCatalogIO.Load().slots
            .Where(s => s != null && !s.retired && s.bindKind == "InstancedMesh" && !string.IsNullOrEmpty(s.folderHint))
            .Select(s => FeatureArtWorkspace.ValidateFolder(s.folderHint, "Assets/GameRes/Raw"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>在整包内烘焙/覆盖 <c>{canonical}.prefab</c> 与 <c>{canonical}_runtime.mat</c>。</summary>
        public static bool TryBakePackage(string packageDir, string canonical, out GameObject prefab, out string error)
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

            if (!packageDir.StartsWith(RawPrefix, StringComparison.OrdinalIgnoreCase))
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

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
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
            var m = (matName ?? "").ToLowerInvariant();
            var n = (nodeName ?? "").ToLowerInvariant();
            if (string.IsNullOrEmpty(m))
            {
                return false;
            }

            foreach (var auxKw in new[] { "wheel", "track", "suspend", "uplink", "core", "pad", "rim", "kit_", "ochre", "emissive", "aux_" })
            {
                if (m.Contains(auxKw) || n.Contains(auxKw))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(canonical) && m.Contains(canonical.ToLowerInvariant()))
            {
                return true;
            }

            return m.Contains("tripo") || m.Contains("hull") || m.Contains("turret") || m.Contains("primary");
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
            var sb = new StringBuilder(rawName.Length);
            foreach (var ch in rawName)
            {
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            }

            var safeName = sb.ToString().Trim('_');
            if (string.IsNullOrEmpty(safeName))
            {
                safeName = "aux_" + cache.Count;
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
            if (srcMat != null)
            {
                var baseCol = srcMat.HasProperty("_BaseColor") ? srcMat.GetColor("_BaseColor")
                    : (srcMat.HasProperty("_Color") ? srcMat.GetColor("_Color") : Color.white);
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", baseCol);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", baseCol);

                var mainTex = srcMat.HasProperty("_BaseMap") ? srcMat.GetTexture("_BaseMap")
                    : (srcMat.HasProperty("_MainTex") ? srcMat.GetTexture("_MainTex") : null);
                if (mainTex != null)
                {
                    if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", mainTex);
                    if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", mainTex);
                }

                if (srcMat.HasProperty("_BumpMap") && mat.HasProperty("_BumpMap"))
                {
                    var bump = srcMat.GetTexture("_BumpMap");
                    if (bump != null) mat.SetTexture("_BumpMap", bump);
                }

                if (srcMat.HasProperty("_Metallic") && mat.HasProperty("_Metallic"))
                {
                    mat.SetFloat("_Metallic", srcMat.GetFloat("_Metallic"));
                }

                var sm = srcMat.HasProperty("_Smoothness") ? srcMat.GetFloat("_Smoothness")
                    : (srcMat.HasProperty("_Glossiness") ? srcMat.GetFloat("_Glossiness") : 0.35f);
                if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", sm);
                if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", sm);

                var emitCol = srcMat.HasProperty("_EmissionColor") ? srcMat.GetColor("_EmissionColor") : Color.black;
                var emitTex = srcMat.HasProperty("_EmissionMap") ? srcMat.GetTexture("_EmissionMap") : null;
                if (emitTex != null || emitCol.maxColorComponent > 0.01f)
                {
                    if (mat.HasProperty("_EmissionMap")) mat.SetTexture("_EmissionMap", emitTex);
                    if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", emitCol);
                    mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
                    mat.EnableKeyword("_EMISSION");
                }
            }

            EditorUtility.SetDirty(mat);
            if (srcMat != null)
            {
                cache[srcMat] = mat;
            }

            return mat;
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
