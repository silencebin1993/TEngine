#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace BinGames.PresentationLab.ArtPreview
{
    /// <summary>
    /// 美术预览资产分类。
    /// </summary>
    public enum ArtAssetCategory
    {
        Combined,
        Machine,
        WeaponModule,
        Building,
        Enemy,
        Boss,
        LogisticsItem,
        EnvironmentLandmark,
        StepPreview,
        Other
    }

    /// <summary>
    /// 单个可预览美术资产条目。
    /// </summary>
    public sealed class ArtPreviewEntry
    {
        public string DisplayName;
        public ArtAssetCategory Category;
        public string AssetPath;
        public GameObject Prefab;
        public GameObject DefaultTurretPrefab;
        public GameObject HighPolyPrefab;
        public string HighPolyAssetPath;
        public bool HasHighPoly => HighPolyPrefab != null;
        public bool IsCombinedMechPreset;
        public string SourceGroup;
    }

    /// <summary>
    /// 可供运行态独立切换挂载的炮塔/武器条目。
    /// </summary>
    public sealed class ArtTurretOption
    {
        public string DisplayName;
        public string AssetPath;
        public GameObject Prefab;
    }

    /// <summary>
    /// 预制体网格与材质静态体检统计。
    /// </summary>
    public struct ArtMeshStats
    {
        public int MeshFilterCount;
        public int VertexCount;
        public int TriangleCount;
        public int MaterialCount;
        public int InstancedMaterialCount;
        public string ShadersSummary;
        public int MaxTextureSize;
        public Vector3 BoundsSize;
        public float GroundMinY;
        public List<string> SocketNames;
    }

    /// <summary>
    /// 扫描并汇总 Assets/GameRes/Raw/Actor 与 Scenes/Environment 下的可预览预制体、步骤对比及默认整机组合。
    /// </summary>
    public static class ArtPreviewAssetCatalog
    {
        private const string ActorRoot = "Assets/GameRes/Raw/Actor";
        private const string EnvironmentRoot = "Assets/GameRes/Raw/Scenes/Environment";
        private const string StepPreviewRoot = "Assets/PresentationLab/ArtPreview/_StepPreview";
        private const string HighPolyRoot = "Assets/PresentationLab/ArtPreview/_HighPoly";
        private const string DefaultChassisPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab";
        private const string DefaultTurretPath = "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_repeater_base/mch_player_repeater_base.prefab";

        /// <summary>
        /// 统计基础 3D 成品包总数（排除置顶整机预设与步骤对比预览）。
        /// </summary>
        public static int CountBasePackages(IReadOnlyList<ArtPreviewEntry> entries)
        {
            if (entries == null)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry == null || entry.IsCombinedMechPreset)
                {
                    continue;
                }
                if (entry.Category == ArtAssetCategory.Combined || entry.Category == ArtAssetCategory.StepPreview)
                {
                    continue;
                }
                count++;
            }
            return count;
        }

        /// <summary>
        /// 按关键字（大小写不敏感）匹配显示名/友好名、资产 ID（无扩展名文件名）或资产路径。
        /// </summary>
        public static bool MatchesSearch(ArtPreviewEntry entry, string query)
        {
            if (entry == null)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            string q = query.Trim();
            if (!string.IsNullOrEmpty(entry.DisplayName) &&
                entry.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(entry.AssetPath))
            {
                if (entry.AssetPath.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
                string assetId = Path.GetFileNameWithoutExtension(entry.AssetPath);
                if (!string.IsNullOrEmpty(assetId) &&
                    assetId.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 扫描全部 Actor、Environment 与 StepPreview 预制体并置顶 1 号机整机预设。
        /// </summary>
        public static List<ArtPreviewEntry> ScanAll()
        {
            var entries = new List<ArtPreviewEntry>();
            var defaultTurret = AssetDatabase.LoadAssetAtPath<GameObject>(DefaultTurretPath);
            var defaultChassis = AssetDatabase.LoadAssetAtPath<GameObject>(DefaultChassisPath);

            // 置顶 1 号机整机预设
            if (defaultChassis != null && defaultTurret != null)
            {
                entries.Add(new ArtPreviewEntry
                {
                    DisplayName = "[整机] 1号机履带底盘 + 连射炮台",
                    Category = ArtAssetCategory.Combined,
                    AssetPath = DefaultChassisPath,
                    Prefab = defaultChassis,
                    DefaultTurretPrefab = defaultTurret,
                    IsCombinedMechPreset = true,
                    SourceGroup = "preset"
                });
            }

            if (!AssetDatabase.IsValidFolder(ActorRoot) &&
                !AssetDatabase.IsValidFolder(EnvironmentRoot) &&
                !AssetDatabase.IsValidFolder(StepPreviewRoot))
            {
                return entries;
            }

            var rawEntries = new List<ArtPreviewEntry>();
            ScanPrefabFolder(ActorRoot, defaultTurret, rawEntries, isEnvironment: false);
            ScanPrefabFolder(EnvironmentRoot, defaultTurret, rawEntries, isEnvironment: true);

            if (AssetDatabase.IsValidFolder(StepPreviewRoot))
            {
                var stepGuids = AssetDatabase.FindAssets("t:Prefab", new[] { StepPreviewRoot });
                foreach (var guid in stepGuids)
                {
                    var path = AssetDatabase.GUIDToAssetPath(guid).Replace('\\', '/');
                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (prefab == null)
                    {
                        continue;
                    }

                    var fileName = Path.GetFileNameWithoutExtension(path);
                    if (fileName.EndsWith("__hipoly", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith("_hipoly", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    rawEntries.Add(new ArtPreviewEntry
                    {
                        DisplayName = $"[{CategoryLabel(ArtAssetCategory.StepPreview)}] {FriendlyStepLabel(fileName)}",
                        Category = ArtAssetCategory.StepPreview,
                        AssetPath = path,
                        Prefab = prefab,
                        DefaultTurretPrefab = defaultTurret,
                        IsCombinedMechPreset = false,
                        SourceGroup = "StepPreview"
                    });
                }
            }

            rawEntries.Sort((a, b) =>
            {
                int cmp = CategoryOrder(a.Category).CompareTo(CategoryOrder(b.Category));
                if (cmp != 0)
                {
                    return cmp;
                }
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            entries.AddRange(rawEntries);

            // 自动配对高模对照 Prefab（仅标注 [含高模]，不增加列表条数）
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrEmpty(entry.AssetPath))
                {
                    continue;
                }
                var fn = Path.GetFileNameWithoutExtension(entry.AssetPath);
                if (TryResolveHighPolyPrefab(entry.AssetPath, fn, out var hiPrefab, out var hiPath))
                {
                    entry.HighPolyPrefab = hiPrefab;
                    entry.HighPolyAssetPath = hiPath;
                    entry.DisplayName += " [含高模]";
                }
            }

            return entries;
        }

        /// <summary>
        /// 按约定路径为指定低模条目自动查找对应的高模对照 Prefab（<c>__hipoly</c> / <c>_HighPoly/</c>）。
        /// </summary>
        public static bool TryResolveHighPolyPrefab(string lowPolyAssetPath, string fileName, out GameObject hiPrefab, out string hiPath)
        {
            hiPrefab = null;
            hiPath = null;
            if (string.IsNullOrEmpty(lowPolyAssetPath) || string.IsNullOrEmpty(fileName))
            {
                return false;
            }

            var normLow = lowPolyAssetPath.Replace('\\', '/');
            var dir = Path.GetDirectoryName(normLow)?.Replace('\\', '/') ?? "";
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(dir))
            {
                candidates.Add($"{dir}/{fileName}__hipoly.prefab");
                candidates.Add($"{dir}/{fileName}_hipoly.prefab");
            }
            candidates.Add($"{HighPolyRoot}/{fileName}/{fileName}__hipoly.prefab");
            candidates.Add($"{HighPolyRoot}/{fileName}/{fileName}.prefab");

            var sep = fileName.IndexOf("__", StringComparison.Ordinal);
            if (sep > 0)
            {
                var baseName = fileName.Substring(0, sep);
                candidates.Add($"{HighPolyRoot}/{baseName}/{baseName}__hipoly.prefab");
                candidates.Add($"{HighPolyRoot}/{baseName}/{baseName}.prefab");
            }

            foreach (var cand in candidates)
            {
                var obj = AssetDatabase.LoadAssetAtPath<GameObject>(cand);
                if (obj != null)
                {
                    hiPrefab = obj;
                    hiPath = cand;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 扫描 Machine/Components 下全部可用武器/炮塔 Prefab，供运行态独立换装。
        /// </summary>
        public static List<ArtTurretOption> ScanTurretPrefabs()
        {
            var outList = new List<ArtTurretOption>();
            const string compRoot = "Assets/GameRes/Raw/Actor/Machine/Components";
            if (!AssetDatabase.IsValidFolder(compRoot))
            {
                return outList;
            }

            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { compRoot }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid).Replace('\\', '/');
                if (string.IsNullOrEmpty(path) || path.Contains("/_"))
                {
                    continue;
                }

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null)
                {
                    continue;
                }

                var fileName = Path.GetFileNameWithoutExtension(path);
                outList.Add(new ArtTurretOption
                {
                    DisplayName = FriendlyAssetLabel(fileName),
                    AssetPath = path,
                    Prefab = prefab
                });
            }

            outList.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            return outList;
        }

        private static string FriendlyStepLabel(string fileName)
        {
            var sep = fileName.IndexOf("__", StringComparison.Ordinal);
            if (sep > 0 && sep + 2 < fileName.Length)
            {
                var node = fileName.Substring(0, sep);
                var step = fileName.Substring(sep + 2);
                return $"{node} · {step}";
            }

            return fileName;
        }

        private static string FriendlyAssetLabel(string fileName)
        {
            switch (fileName.ToLowerInvariant())
            {
                case "mch_player_tracked_base":
                    return "战斗履带底盘 (mch_player_tracked_base)";
                case "mch_player_wheeled_base":
                    return "搬运轮式底盘 (mch_player_wheeled_base)";
                case "mch_player_repeater_base":
                    return "连射器炮台 (mch_player_repeater_base)";
                default:
                    return fileName;
            }
        }

        /// <summary>
        /// 获取默认连射炮台预制体。
        /// </summary>
        public static GameObject LoadDefaultTurretPrefab()
        {
            return AssetDatabase.LoadAssetAtPath<GameObject>(DefaultTurretPath);
        }

        /// <summary>
        /// 统计指定根节点（含挂载子部件）的网格、材质、包围盒、接地误差与挂点信息。
        /// </summary>
        public static ArtMeshStats MeasureRoot(GameObject root)
        {
            var stats = new ArtMeshStats
            {
                SocketNames = new List<string>()
            };

            if (root == null)
            {
                stats.ShadersSummary = "-";
                return stats;
            }

            var meshFilters = root.GetComponentsInChildren<MeshFilter>(true);
            var meshRenderers = root.GetComponentsInChildren<MeshRenderer>(true);
            var uniqueMats = new HashSet<Material>();
            var shaderNames = new HashSet<string>();

            var hasBounds = false;
            var minPos = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var maxPos = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            foreach (var mf in meshFilters)
            {
                if (mf == null || mf.sharedMesh == null)
                {
                    continue;
                }

                stats.MeshFilterCount++;
                var mesh = mf.sharedMesh;
                stats.VertexCount += mesh.vertexCount;

                int subCount = mesh.subMeshCount;
                for (int s = 0; s < subCount; s++)
                {
                    stats.TriangleCount += (int)(mesh.GetIndexCount(s) / 3);
                }

                var relMatrix = GetMatrixRelativeToRoot(mf.transform, root.transform);
                var b = mesh.bounds;
                var ext = b.extents;
                var cen = b.center;

                // 变换包围盒 8 个角点到根空间，计算精确合围尺寸与接地 minY
                for (int ix = -1; ix <= 1; ix += 2)
                {
                    for (int iy = -1; iy <= 1; iy += 2)
                    {
                        for (int iz = -1; iz <= 1; iz += 2)
                        {
                            var corner = cen + new Vector3(ext.x * ix, ext.y * iy, ext.z * iz);
                            var p = relMatrix.MultiplyPoint3x4(corner);
                            minPos = Vector3.Min(minPos, p);
                            maxPos = Vector3.Max(maxPos, p);
                            hasBounds = true;
                        }
                    }
                }
            }

            int maxTex = 0;
            foreach (var mr in meshRenderers)
            {
                if (mr == null)
                {
                    continue;
                }

                foreach (var mat in mr.sharedMaterials)
                {
                    if (mat == null || !uniqueMats.Add(mat))
                    {
                        continue;
                    }

                    if (mat.enableInstancing)
                    {
                        stats.InstancedMaterialCount++;
                    }
                    if (mat.shader != null)
                    {
                        shaderNames.Add(ShortShaderName(mat.shader.name));
                    }

                    maxTex = Mathf.Max(maxTex, ReadMaxTexSize(mat, "_BaseMap"));
                    maxTex = Mathf.Max(maxTex, ReadMaxTexSize(mat, "_MainTex"));
                    maxTex = Mathf.Max(maxTex, ReadMaxTexSize(mat, "_BumpMap"));
                    maxTex = Mathf.Max(maxTex, ReadMaxTexSize(mat, "_MetallicGlossMap"));
                    maxTex = Mathf.Max(maxTex, ReadMaxTexSize(mat, "_OcclusionMap"));
                    maxTex = Mathf.Max(maxTex, ReadMaxTexSize(mat, "_EmissionMap"));
                }
            }

            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t != null && t.name.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
                {
                    stats.SocketNames.Add(t.name);
                }
            }

            stats.MaterialCount = uniqueMats.Count;
            stats.ShadersSummary = shaderNames.Count > 0 ? string.Join(", ", shaderNames) : "-";
            stats.MaxTextureSize = maxTex;
            if (hasBounds)
            {
                stats.BoundsSize = maxPos - minPos;
                stats.GroundMinY = minPos.y;
            }

            return stats;
        }

        private static Matrix4x4 GetMatrixRelativeToRoot(Transform target, Transform root)
        {
            var stack = new Stack<Transform>();
            var cur = target;
            while (cur != null && cur != root)
            {
                stack.Push(cur);
                cur = cur.parent;
            }

            var mat = Matrix4x4.identity;
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                mat *= Matrix4x4.TRS(t.localPosition, t.localRotation, t.localScale);
            }
            return mat;
        }

        private static int ReadMaxTexSize(Material mat, string propName)
        {
            if (!mat.HasProperty(propName))
            {
                return 0;
            }
            var tex = mat.GetTexture(propName);
            if (tex == null)
            {
                return 0;
            }
            return Mathf.Max(tex.width, tex.height);
        }

        private static string ShortShaderName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName))
            {
                return "Null";
            }
            if (fullName == "Universal Render Pipeline/Lit")
            {
                return "URP/Lit";
            }
            if (fullName == "Universal Render Pipeline/Simple Lit")
            {
                return "URP/SimpleLit";
            }
            return fullName;
        }

        private static void ScanPrefabFolder(
            string rootFolder,
            GameObject defaultTurret,
            List<ArtPreviewEntry> output,
            bool isEnvironment)
        {
            if (!AssetDatabase.IsValidFolder(rootFolder))
            {
                return;
            }

            var guids = AssetDatabase.FindAssets("t:Prefab", new[] { rootFolder });
            foreach (var guid in guids)
            {
                var path = AssetDatabase.GUIDToAssetPath(guid).Replace('\\', '/');
                if (string.IsNullOrEmpty(path) || path.Contains("/_"))
                {
                    continue;
                }

                var fileName = Path.GetFileNameWithoutExtension(path);
                if (IsHighPolyFileName(fileName))
                {
                    continue;
                }

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null)
                {
                    continue;
                }

                var cat = ClassifyPath(path);
                output.Add(new ArtPreviewEntry
                {
                    DisplayName = $"[{CategoryLabel(cat)}] {FriendlyAssetLabel(fileName)}",
                    Category = cat,
                    AssetPath = path,
                    Prefab = prefab,
                    DefaultTurretPrefab = defaultTurret,
                    IsCombinedMechPreset = false,
                    SourceGroup = isEnvironment ? "Environment" : cat.ToString()
                });
            }
        }

        private static bool IsHighPolyFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }
            return fileName.EndsWith("__hipoly", StringComparison.OrdinalIgnoreCase) ||
                   fileName.EndsWith("_hipoly", StringComparison.OrdinalIgnoreCase);
        }

        private static ArtAssetCategory ClassifyPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return ArtAssetCategory.Other;
            }

            string norm = path.Replace('\\', '/');
            string fileName = Path.GetFileNameWithoutExtension(norm);

            if (norm.Contains("/_StepPreview/", StringComparison.OrdinalIgnoreCase))
            {
                return ArtAssetCategory.StepPreview;
            }
            if (norm.Contains("/Scenes/Environment/", StringComparison.OrdinalIgnoreCase))
            {
                return ArtAssetCategory.EnvironmentLandmark;
            }
            if (norm.Contains("/Machine/Components/", StringComparison.OrdinalIgnoreCase))
            {
                return ArtAssetCategory.WeaponModule;
            }
            if (norm.Contains("/Machine/", StringComparison.OrdinalIgnoreCase))
            {
                return ArtAssetCategory.Machine;
            }
            if (norm.Contains("/Building/", StringComparison.OrdinalIgnoreCase))
            {
                return ArtAssetCategory.Building;
            }
            if (norm.Contains("/Enemy/", StringComparison.OrdinalIgnoreCase))
            {
                if (fileName.StartsWith("bos_", StringComparison.OrdinalIgnoreCase) ||
                    norm.Contains("/Boss/", StringComparison.OrdinalIgnoreCase))
                {
                    return ArtAssetCategory.Boss;
                }
                return ArtAssetCategory.Enemy;
            }
            if (norm.Contains("/Logistics/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("/Item/", StringComparison.OrdinalIgnoreCase))
            {
                return ArtAssetCategory.LogisticsItem;
            }
            return ArtAssetCategory.Other;
        }

        private static int CategoryOrder(ArtAssetCategory c)
        {
            switch (c)
            {
                case ArtAssetCategory.Combined: return 0;
                case ArtAssetCategory.Machine: return 1;
                case ArtAssetCategory.WeaponModule: return 2;
                case ArtAssetCategory.Building: return 3;
                case ArtAssetCategory.Enemy: return 4;
                case ArtAssetCategory.Boss: return 5;
                case ArtAssetCategory.LogisticsItem: return 6;
                case ArtAssetCategory.EnvironmentLandmark: return 7;
                case ArtAssetCategory.StepPreview: return 8;
                default: return 9;
            }
        }

        private static string CategoryLabel(ArtAssetCategory c)
        {
            switch (c)
            {
                case ArtAssetCategory.Combined: return "整机";
                case ArtAssetCategory.Machine: return "机体";
                case ArtAssetCategory.WeaponModule: return "武器模块";
                case ArtAssetCategory.Building: return "建筑";
                case ArtAssetCategory.Enemy: return "敌人";
                case ArtAssetCategory.Boss: return "首领";
                case ArtAssetCategory.LogisticsItem: return "物流道具";
                case ArtAssetCategory.EnvironmentLandmark: return "环境地标";
                case ArtAssetCategory.StepPreview: return "步骤对比";
                default: return "其他";
            }
        }
    }
}
#endif
