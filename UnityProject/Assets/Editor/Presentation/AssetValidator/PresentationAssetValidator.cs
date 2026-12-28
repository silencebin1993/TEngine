// PL-ART-02 / PL-INF-05 → production/design/presentation-track/handoff/PL-INF-05.md
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// PL-INF-05 / PL-ART-02 正式美术资产导入校验器（纯函数可复用，支持菜单与命令行）。
    /// 对照规则：无 SkinnedMeshRenderer / Animator / Collider、材质启用 GPU Instancing、无 .001 后缀、
    /// 节点名仅 a-z0-9_、三角数不超上限。
    /// </summary>
    public static class PresentationAssetValidator
    {
        public const int DefaultMaxTriangles = 25000;
        private static readonly Regex ValidNodeName = new Regex(@"^[a-z0-9_]+$", RegexOptions.Compiled);

        public static List<string> ValidateGameObject(GameObject root, int maxTriangles = DefaultMaxTriangles)
        {
            var issues = new List<string>();
            if (root == null)
            {
                issues.Add("ASSET_NULL");
                return issues;
            }

            if (root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length > 0)
            {
                issues.Add("ASSET_HAS_SKINNED_MESH");
            }
            if (root.GetComponentsInChildren<Animator>(true).Length > 0)
            {
                issues.Add("ASSET_HAS_ANIMATOR");
            }
            if (root.GetComponentsInChildren<Collider>(true).Length > 0)
            {
                issues.Add("ASSET_HAS_COLLIDER");
            }

            int totalTris = 0;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == root.transform) continue;
                string n = t.name;
                if (Regex.IsMatch(n, @"\.\d{3}$"))
                {
                    issues.Add($"NODE_DUP_SUFFIX:{n}");
                }
                else if (!ValidNodeName.IsMatch(n))
                {
                    issues.Add($"NODE_INVALID_NAME:{n}");
                }
            }

            foreach (MeshFilter mf in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null) continue;
                totalTris += mf.sharedMesh.triangles.Length / 3;
            }
            if (totalTris > maxTriangles)
            {
                issues.Add($"TRI_OVER_BUDGET:{totalTris}>{maxTriangles}");
            }

            foreach (MeshRenderer mr in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                foreach (Material m in mr.sharedMaterials)
                {
                    if (m == null)
                    {
                        issues.Add($"MAT_NULL:{mr.name}");
                        continue;
                    }
                    if (!m.enableInstancing)
                    {
                        issues.Add($"MAT_NO_INSTANCING:{m.name}");
                    }
                }
            }
            return issues;
        }

        [MenuItem("QA/表现泳道/校验选中资产")]
        public static void ValidateSelection()
        {
            GameObject go = Selection.activeGameObject;
            if (go == null)
            {
                Debug.LogWarning("[PresentationAssetValidator] 请先选中一个 Prefab 或场景节点");
                return;
            }
            List<string> issues = ValidateGameObject(go);
            Debug.Log(issues.Count == 0
                ? $"[PresentationAssetValidator] {go.name}: PASS (0 issues)"
                : $"[PresentationAssetValidator] {go.name}: {issues.Count} issue(s): {string.Join(", ", issues)}");
        }

        public static void RunFromCommandLine()
        {
            string pathsEnv = Environment.GetEnvironmentVariable("PL_ASSET_PATHS") ?? string.Empty;
            string[] paths = pathsEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            int totalIssues = 0;
            foreach (string p in paths)
            {
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(p.Trim());
                List<string> issues = ValidateGameObject(prefab);
                totalIssues += issues.Count;
                Debug.Log($"[PL-ASSET] {p}: {issues.Count} issue(s) {string.Join(", ", issues)}");
            }
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(totalIssues == 0 ? 0 : 1);
            }
        }
    }
}
