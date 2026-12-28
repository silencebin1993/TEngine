using System;
using System.IO;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    [Serializable]
    public sealed class ArtMountEntry
    {
        public string assetId;
        public string[] sockets;
        public string[] parts;
    }

    /// <summary>art_mount_data.json 视图层只读核对读取器；文件不存在或无效时安全返回 null。</summary>
    [Serializable]
    public sealed class ArtMountData
    {
        public int version;
        public ArtMountEntry[] entries;

        public static ArtMountData TryLoadFromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                ArtMountData data = JsonUtility.FromJson<ArtMountData>(json);
                return data != null && data.version > 0 ? data : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static ArtMountData LoadFromFileOrNull(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }

            try
            {
                return TryLoadFromJson(File.ReadAllText(path));
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
