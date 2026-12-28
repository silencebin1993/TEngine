#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace BinGames.PresentationLab.ArtPreview
{
    /// <summary>
    /// 美术资产审查标记状态。
    /// </summary>
    public enum ArtReviewStatus
    {
        None = 0,
        Pass = 1,
        MinorFix = 2,
        Rebake = 3
    }

    /// <summary>
    /// 单条美术资产审查决定（与 JsonUtility 兼容）。
    /// </summary>
    [Serializable]
    public sealed class ArtReviewDecision
    {
        public string assetPath;
        public string assetId;
        public string status;
        public string note;
        public string updatedAtUtc;
    }

    /// <summary>
    /// 独立审查记录持久化存储（默认写入 Assets/GameRes/Art/Production~/hub/art_review_decisions.json，严禁触碰 hub/index.json）。
    /// </summary>
    public sealed class ArtPreviewReviewStore
    {
        public const string DefaultRelativePath = "Assets/GameRes/Art/Production~/hub/art_review_decisions.json";

        private const int CurrentSchemaVersion = 1;
        private readonly string _customFilePath;
        private string _resolvedFilePath;
        private readonly Dictionary<string, ArtReviewDecision> _decisions =
            new Dictionary<string, ArtReviewDecision>(StringComparer.OrdinalIgnoreCase);

        [Serializable]
        private sealed class ArtReviewStoreFile
        {
            public int schemaVersion = CurrentSchemaVersion;
            public string updatedAtUtc = "";
            public List<ArtReviewDecision> items = new List<ArtReviewDecision>();
        }

        public static string DefaultFilePath =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "GameRes/Art/Production~/hub/art_review_decisions.json"));

        public string FilePath => ResolveFilePath();

        public int Count => _decisions.Count;

        public ArtPreviewReviewStore(string customFilePath = null)
        {
            if (string.IsNullOrWhiteSpace(customFilePath))
            {
                _customFilePath = null;
                _resolvedFilePath = null;
            }
            else
            {
                _customFilePath = Path.GetFullPath(customFilePath);
                GuardNotIndexJson(_customFilePath);
                _resolvedFilePath = _customFilePath;
            }
        }

        private string ResolveFilePath()
        {
            if (string.IsNullOrEmpty(_resolvedFilePath))
            {
                _resolvedFilePath = string.IsNullOrWhiteSpace(_customFilePath)
                    ? DefaultFilePath
                    : _customFilePath;
                GuardNotIndexJson(_resolvedFilePath);
            }
            return _resolvedFilePath;
        }

        /// <summary>
        /// 从磁盘重新加载全部审查标记与备注。
        /// </summary>
        public void Load()
        {
            string filePath = ResolveFilePath();
            _decisions.Clear();
            if (!File.Exists(filePath))
            {
                return;
            }

            try
            {
                string json = File.ReadAllText(filePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return;
                }

                var file = JsonUtility.FromJson<ArtReviewStoreFile>(json);
                if (file == null || file.items == null)
                {
                    return;
                }

                for (int i = 0; i < file.items.Count; i++)
                {
                    var item = file.items[i];
                    if (item == null || string.IsNullOrWhiteSpace(item.assetPath))
                    {
                        continue;
                    }

                    string norm = NormalizeAssetPath(item.assetPath);
                    item.assetPath = norm;
                    if (string.IsNullOrEmpty(item.assetId))
                    {
                        item.assetId = Path.GetFileNameWithoutExtension(norm);
                    }
                    item.status = StatusCode(ParseStatus(item.status));
                    item.note = item.note ?? string.Empty;
                    _decisions[norm] = item;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ArtPreviewReviewStore] 读取审查文件失败: {filePath}\n{ex.Message}");
            }
        }

        /// <summary>
        /// 将当前全部审查记录写入磁盘（UTF-8 无 BOM，原子替换）。
        /// </summary>
        public void Save()
        {
            string filePath = ResolveFilePath();
            GuardNotIndexJson(filePath);

            var sortedItems = new List<ArtReviewDecision>(_decisions.Values);
            sortedItems.Sort((a, b) => string.Compare(a.assetPath, b.assetPath, StringComparison.OrdinalIgnoreCase));

            var payload = new ArtReviewStoreFile
            {
                schemaVersion = CurrentSchemaVersion,
                updatedAtUtc = DateTime.UtcNow.ToString("o"),
                items = sortedItems
            };

            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonUtility.ToJson(payload, prettyPrint: true);
            string tempPath = filePath + ".tmp";
            var utf8NoBom = new UTF8Encoding(false);
            File.WriteAllText(tempPath, json, utf8NoBom);
            File.Copy(tempPath, filePath, overwrite: true);
            File.Delete(tempPath);
        }

        /// <summary>
        /// 获取指定资产的审查记录。
        /// </summary>
        public bool TryGet(string assetPath, out ArtReviewDecision decision)
        {
            decision = null;
            if (string.IsNullOrWhiteSpace(assetPath))
            {
                return false;
            }
            return _decisions.TryGetValue(NormalizeAssetPath(assetPath), out decision);
        }

        /// <summary>
        /// 获取指定资产的审查状态。
        /// </summary>
        public ArtReviewStatus GetStatus(string assetPath)
        {
            return TryGet(assetPath, out var decision)
                ? ParseStatus(decision.status)
                : ArtReviewStatus.None;
        }

        /// <summary>
        /// 获取指定资产的审查备注。
        /// </summary>
        public string GetNote(string assetPath)
        {
            return TryGet(assetPath, out var decision)
                ? (decision.note ?? string.Empty)
                : string.Empty;
        }

        /// <summary>
        /// 获取用于列表显示的简短中文徽标，例如 [通过] / [小修] / [待重拼]。
        /// </summary>
        public string GetBadge(string assetPath)
        {
            return StatusBadge(GetStatus(assetPath));
        }

        /// <summary>
        /// 设置或更新指定资产的审查状态与备注，并立即持久化到磁盘。
        /// </summary>
        public void SetDecision(string assetPath, ArtReviewStatus status, string note)
        {
            if (string.IsNullOrWhiteSpace(assetPath))
            {
                return;
            }

            string norm = NormalizeAssetPath(assetPath);
            string trimmedNote = (note ?? string.Empty).Trim();

            if (status == ArtReviewStatus.None && string.IsNullOrEmpty(trimmedNote))
            {
                if (_decisions.Remove(norm))
                {
                    Save();
                }
                return;
            }

            _decisions[norm] = new ArtReviewDecision
            {
                assetPath = norm,
                assetId = Path.GetFileNameWithoutExtension(norm),
                status = StatusCode(status),
                note = trimmedNote,
                updatedAtUtc = DateTime.UtcNow.ToString("o")
            };
            Save();
        }

        /// <summary>
        /// 清除指定资产的审查状态与备注，并立即持久化到磁盘。
        /// </summary>
        public void Clear(string assetPath)
        {
            if (string.IsNullOrWhiteSpace(assetPath))
            {
                return;
            }

            string norm = NormalizeAssetPath(assetPath);
            if (_decisions.Remove(norm))
            {
                Save();
            }
        }

        public static string NormalizeAssetPath(string assetPath)
        {
            return (assetPath ?? string.Empty).Replace('\\', '/').Trim();
        }

        public static string StatusCode(ArtReviewStatus status)
        {
            switch (status)
            {
                case ArtReviewStatus.Pass: return "pass";
                case ArtReviewStatus.MinorFix: return "minor_fix";
                case ArtReviewStatus.Rebake: return "rebake";
                default: return string.Empty;
            }
        }

        public static ArtReviewStatus ParseStatus(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return ArtReviewStatus.None;
            }

            switch (code.Trim().ToLowerInvariant())
            {
                case "pass":
                case "通过":
                    return ArtReviewStatus.Pass;
                case "minor_fix":
                case "minorfix":
                case "小修":
                    return ArtReviewStatus.MinorFix;
                case "rebake":
                case "待重拼":
                    return ArtReviewStatus.Rebake;
                default:
                    return ArtReviewStatus.None;
            }
        }

        public static string StatusLabel(ArtReviewStatus status)
        {
            switch (status)
            {
                case ArtReviewStatus.Pass: return "通过";
                case ArtReviewStatus.MinorFix: return "小修";
                case ArtReviewStatus.Rebake: return "待重拼";
                default: return "未标记";
            }
        }

        public static string StatusBadge(ArtReviewStatus status)
        {
            switch (status)
            {
                case ArtReviewStatus.Pass: return "[通过]";
                case ArtReviewStatus.MinorFix: return "[小修]";
                case ArtReviewStatus.Rebake: return "[待重拼]";
                default: return string.Empty;
            }
        }

        private static void GuardNotIndexJson(string path)
        {
            if (string.Equals(Path.GetFileName(path), "index.json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"[ArtPreviewReviewStore] 严禁将审查记录写入 hub/index.json: {path}");
            }
        }
    }
}
#endif
