using System;

namespace YooAsset.Editor
{
    /// <summary>
    /// 项目自定义 YooAsset 忽略规则：在内置 NormalIgnoreRule 基础上静默忽略 OBJ 附带的 .mtl 材质说明文件，
    /// 避免每次 EditorSimulateMode 构建反复刷出 38 条 "Cannot pack default asset" 警告。
    /// </summary>
    public sealed class ProjectIgnoreRule : IIgnoreRule
    {
        private readonly NormalIgnoreRule _inner = new NormalIgnoreRule();

        public bool IsIgnore(AssetInfo assetInfo)
        {
            if (assetInfo != null && string.Equals(assetInfo.FileExtension, ".mtl", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return _inner.IsIgnore(assetInfo);
        }
    }
}
