using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GameLogic.View.Presentation.Art;
using UnityEditor;
using UnityEngine;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// 扫描 art_content_map.json 中全部 Prefab 的 skt_* 挂点（含根空间局部坐标）与 parts，
    /// 生成 Assets/GameRes/Raw/Configs/ArtBinding/art_mount_data.json。
    /// 严禁添加 [MenuItem]，由静态方法或命令行 -executeMethod 调用。
    /// </summary>
    public static class ArtMountDataGenerator
    {
        public const string ContentMapAssetPath = "Assets/GameRes/Raw/Configs/ArtBinding/art_content_map.json";
        public const string OutputAssetPath = "Assets/GameRes/Raw/Configs/ArtBinding/art_mount_data.json";
        private const string RawRootAssetPath = "Assets/GameRes/Raw";

        [Serializable]
        private sealed class SocketPoseRecord
        {
            public string name;
            public Vector3 localPos;
        }

        [Serializable]
        private sealed class MountEntryRecord
        {
            public string assetId;
            public string[] sockets;
            public SocketPoseRecord[] socketPoses;
            public string[] parts;
        }

        [Serializable]
        private sealed class MountDataFile
        {
            public int version;
            public MountEntryRecord[] entries;
        }

        public static string Generate()
        {
            string mapFullPath = ToAbsolutePath(ContentMapAssetPath);
            if (!File.Exists(mapFullPath))
            {
                throw new FileNotFoundException($"Missing art_content_map.json at {mapFullPath}");
            }

            string json = File.ReadAllText(mapFullPath, Encoding.UTF8);
            ArtContentMap map = ArtContentMap.LoadFromJson(json, out string errReason, out string errDetail);
            if (map == null || !map.IsValid)
            {
                throw new InvalidOperationException($"Invalid art_content_map.json ({errReason}): {errDetail}");
            }

            var uniqueCatalogKeys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ArtContentMapEntry> kv in map.Entries)
            {
                if (kv.Value != null && !string.IsNullOrWhiteSpace(kv.Value.catalogKey))
                {
                    uniqueCatalogKeys.Add(kv.Value.catalogKey.Trim());
                }
            }

            var prefabByStem = BuildPrefabIndex();
            var entries = new List<MountEntryRecord>(uniqueCatalogKeys.Count);
            int withSocketsCount = 0;
            int withMuzzleCount = 0;
            int missingPrefabCount = 0;

            foreach (string assetId in uniqueCatalogKeys)
            {
                if (!prefabByStem.TryGetValue(assetId, out string prefabPath))
                {
                    missingPrefabCount++;
                    Debug.LogWarning($"[ArtMountDataGenerator] Prefab not found for catalogKey: {assetId}");
                    continue;
                }

                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                if (prefab == null)
                {
                    missingPrefabCount++;
                    Debug.LogWarning($"[ArtMountDataGenerator] Failed to load Prefab: {prefabPath}");
                    continue;
                }

                var socketNames = new List<string>();
                var socketPoses = new List<SocketPoseRecord>();
                var seenSockets = new HashSet<string>(StringComparer.Ordinal);
                var partNames = new List<string>();
                var seenParts = new HashSet<string>(StringComparer.Ordinal);
                bool hasMuzzle = false;

                Transform root = prefab.transform;
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if (t == null || t == root)
                    {
                        continue;
                    }

                    string n = t.name;
                    if (n.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
                    {
                        if (seenSockets.Add(n))
                        {
                            Vector3 lp = root.InverseTransformPoint(t.position);
                            lp.x = Round5(lp.x);
                            lp.y = Round5(lp.y);
                            lp.z = Round5(lp.z);
                            socketNames.Add(n);
                            socketPoses.Add(new SocketPoseRecord { name = n, localPos = lp });
                            if (n.StartsWith("skt_muzzle", StringComparison.OrdinalIgnoreCase))
                            {
                                hasMuzzle = true;
                            }
                        }
                    }
                    else
                    {
                        bool isMeshPart = t.GetComponent<MeshFilter>() != null || t.GetComponent<SkinnedMeshRenderer>() != null;
                        bool isNamedPart = n.StartsWith("p_", StringComparison.OrdinalIgnoreCase) || n.StartsWith("j_", StringComparison.OrdinalIgnoreCase);
                        if ((isMeshPart || isNamedPart) && seenParts.Add(n))
                        {
                            partNames.Add(n);
                        }
                    }
                }

                socketNames.Sort(StringComparer.Ordinal);
                socketPoses.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
                partNames.Sort(StringComparer.Ordinal);

                if (socketNames.Count > 0)
                {
                    withSocketsCount++;
                }

                if (hasMuzzle)
                {
                    withMuzzleCount++;
                }

                entries.Add(new MountEntryRecord
                {
                    assetId = assetId,
                    sockets = socketNames.ToArray(),
                    socketPoses = socketPoses.ToArray(),
                    parts = partNames.ToArray(),
                });
            }

            var output = new MountDataFile
            {
                version = 1,
                entries = entries.ToArray(),
            };

            string outputFullPath = ToAbsolutePath(OutputAssetPath);
            string dir = Path.GetDirectoryName(outputFullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string outJson = JsonUtility.ToJson(output, true);
            File.WriteAllText(outputFullPath, outJson, new UTF8Encoding(false));
            AssetDatabase.ImportAsset(OutputAssetPath, ImportAssetOptions.ForceUpdate);

            string summary = $"[ArtMountDataGenerator] Wrote {OutputAssetPath}: entries={entries.Count}, withSockets={withSocketsCount}, withMuzzle={withMuzzleCount}, missingPrefabs={missingPrefabCount}";
            Debug.Log(summary);
            return summary;
        }

        public static void GenerateFromCommandLine()
        {
            string summary = Generate();
            Console.WriteLine(summary);
        }

        private static Dictionary<string, string> BuildPrefabIndex()
        {
            var index = new Dictionary<string, string>(StringComparer.Ordinal);
            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { RawRootAssetPath });
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrEmpty(stem) && !index.ContainsKey(stem))
                {
                    index.Add(stem, path);
                }
            }

            return index;
        }

        private static float Round5(float value)
        {
            float r = Mathf.Round(value * 100000f) / 100000f;
            return Math.Abs(r) < 1e-6f ? 0f : r;
        }

        private static string ToAbsolutePath(string assetPath)
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath) ?? string.Empty;
            return Path.GetFullPath(Path.Combine(projectRoot, assetPath));
        }
    }
}
