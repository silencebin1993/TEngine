using System;
using System.IO;

namespace YooAsset.Editor
{
    /// <summary>
    /// 项目自定义 YooAsset 忽略规则：在内置 NormalIgnoreRule 基础上静默忽略 OBJ 附带的 .mtl 材质说明文件、
    /// Assets/GameRes/Raw/Actor/ 下的母带源文件（*_src.fbx 与 *_rig.json），
    /// 以及 Assets/GameRes/Art/ThirdParty/ 下的 .unity 演示场景和演示辅助预制体，
    /// 避免每次 EditorSimulateMode 构建刷出警告并防止源件与演示垃圾打入运行包（不影响 Editor 工具与自检）。
    /// </summary>
    public sealed class ProjectIgnoreRule : IIgnoreRule
    {
        private const string ActorRootPrefix = "Assets/GameRes/Raw/Actor/";
        private const string ThirdPartyRootPrefix = "Assets/GameRes/Art/ThirdParty/";
        private readonly NormalIgnoreRule _inner = new NormalIgnoreRule();

        public bool IsIgnore(AssetInfo assetInfo)
        {
            if (assetInfo != null)
            {
                if (string.Equals(assetInfo.FileExtension, ".mtl", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                string path = assetInfo.AssetPath;
                if (!string.IsNullOrEmpty(path))
                {
                    string normalized = path.Replace('\\', '/');
                    if (normalized.StartsWith(ActorRootPrefix, StringComparison.OrdinalIgnoreCase) &&
                        (normalized.EndsWith("_src.fbx", StringComparison.OrdinalIgnoreCase) ||
                         normalized.EndsWith("_rig.json", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }

                    if (normalized.StartsWith(ThirdPartyRootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(assetInfo.FileExtension, ".unity", StringComparison.OrdinalIgnoreCase) ||
                            normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        string fileName = Path.GetFileName(normalized);
                        if (string.Equals(fileName, "Global Volume.prefab", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fileName, "Ground Plane.prefab", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fileName, "Light.prefab", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fileName, "Explosions Base.prefab", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            return _inner.IsIgnore(assetInfo);
        }
    }
}
