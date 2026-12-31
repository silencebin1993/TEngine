using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    [Serializable]
    public sealed class ArtContentMapEntry
    {
        public string contentId;
        public string kind;
        public string catalogKey;
        public string note;
        public float visualScale;
        public float visualYawOffsetDeg;
    }

    [Serializable]
    public sealed class ArtContentMapData
    {
        public int version;
        public ArtContentMapEntry[] entries;
    }

    /// <summary>
    /// art_content_map.json 运行时解析与强校验（PL-ART-01）。
    /// 缺表返回 ART_MAP_MISSING；坏 JSON、空 entries、重复 contentId、必填项缺失一律整表拒用并返回 ART_MAP_INVALID，零未捕获异常。
    /// </summary>
    public sealed class ArtContentMap
    {
        public const string Location = "art_content_map";

        private static readonly Dictionary<string, ArtContentMapEntry> EmptyMap =
            new Dictionary<string, ArtContentMapEntry>(0, StringComparer.Ordinal);

        private readonly Dictionary<string, ArtContentMapEntry> _byContentId;

        public int Version { get; }
        public bool IsValid { get; }
        public string ErrorReason { get; }
        public string ErrorDetail { get; }
        public int EntryCount => _byContentId.Count;
        public IReadOnlyDictionary<string, ArtContentMapEntry> Entries => _byContentId;

        private ArtContentMap(
            int version,
            bool isValid,
            string errorReason,
            string errorDetail,
            Dictionary<string, ArtContentMapEntry> byContentId)
        {
            Version = version;
            IsValid = isValid;
            ErrorReason = errorReason ?? ArtResolveReason.None;
            ErrorDetail = errorDetail ?? string.Empty;
            _byContentId = byContentId ?? EmptyMap;
        }

        public static ArtContentMap Missing(string detail = null)
        {
            return new ArtContentMap(
                0,
                false,
                ArtResolveReason.MapMissing,
                detail ?? "art_content_map.json not found",
                EmptyMap);
        }

        public static ArtContentMap LoadFromJson(string json, out string errorReason, out string detail)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                errorReason = ArtResolveReason.MapMissing;
                detail = "empty art_content_map payload";
                return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
            }

            string trimmed = json.Trim();
            if (trimmed[0] != '{' || trimmed[trimmed.Length - 1] != '}')
            {
                errorReason = ArtResolveReason.MapInvalid;
                detail = "JSON root is not an object";
                return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
            }

            ArtContentMapData data;
            try
            {
                data = JsonUtility.FromJson<ArtContentMapData>(trimmed);
            }
            catch (Exception ex)
            {
                errorReason = ArtResolveReason.MapInvalid;
                detail = $"JSON parse failed: {ex.Message}";
                return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
            }

            if (data == null || data.version <= 0 || data.entries == null || data.entries.Length == 0)
            {
                errorReason = ArtResolveReason.MapInvalid;
                detail = "missing valid version or empty entries";
                return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
            }

            var map = new Dictionary<string, ArtContentMapEntry>(data.entries.Length, StringComparer.Ordinal);
            for (int i = 0; i < data.entries.Length; i++)
            {
                ArtContentMapEntry entry = data.entries[i];
                if (entry == null)
                {
                    errorReason = ArtResolveReason.MapInvalid;
                    detail = $"entries[{i}] is null";
                    return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
                }

                if (string.IsNullOrWhiteSpace(entry.contentId))
                {
                    errorReason = ArtResolveReason.MapInvalid;
                    detail = $"entries[{i}].contentId is empty";
                    return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
                }

                if (string.IsNullOrWhiteSpace(entry.catalogKey))
                {
                    errorReason = ArtResolveReason.MapInvalid;
                    detail = $"entries[{i}] ({entry.contentId}) catalogKey is empty";
                    return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
                }

                if (map.ContainsKey(entry.contentId))
                {
                    errorReason = ArtResolveReason.MapInvalid;
                    detail = $"duplicate contentId: {entry.contentId}";
                    return new ArtContentMap(0, false, errorReason, detail, EmptyMap);
                }

                map.Add(entry.contentId, entry);
            }

            errorReason = ArtResolveReason.None;
            detail = string.Empty;
            return new ArtContentMap(data.version, true, errorReason, detail, map);
        }

        public bool TryGet(string contentId, out ArtContentMapEntry entry)
        {
            if (!IsValid || string.IsNullOrEmpty(contentId))
            {
                entry = null;
                return false;
            }

            return _byContentId.TryGetValue(contentId, out entry);
        }

        public bool TryResolveCatalogKey(string contentId, out string catalogKey, out string reason)
        {
            if (!IsValid)
            {
                catalogKey = null;
                reason = string.IsNullOrEmpty(ErrorReason) ? ArtResolveReason.MapInvalid : ErrorReason;
                return false;
            }

            if (string.IsNullOrEmpty(contentId) || !_byContentId.TryGetValue(contentId, out ArtContentMapEntry entry))
            {
                catalogKey = null;
                reason = ArtResolveReason.SlotUnbound;
                return false;
            }

            if (string.IsNullOrWhiteSpace(entry.catalogKey))
            {
                catalogKey = null;
                reason = ArtResolveReason.SlotUnbound;
                return false;
            }

            catalogKey = entry.catalogKey;
            reason = ArtResolveReason.None;
            return true;
        }
    }
}
