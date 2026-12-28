using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// 六足 VAT 合并多子网网格构建器（纯命令行 -executeMethod 入口，不注册编辑器菜单）。
    /// 保留 Unity 导入 FBX 后的全部硬边法线/UV 拆点顶点与三角形（绝不焊接、绝不 Optimize），
    /// 按原始 Prefab 4 套独立 2K PBR 材质精确拆分为 4 个 Submesh：
    ///   Submesh 0 = p_hull（机身主材质）
    ///   Submesh 1 = p_leg_upper_*（6 条上腿节）
    ///   Submesh 2 = p_leg_lower_*（6 条下腿节）
    ///   Submesh 3 = p_leg_foot_*（6 只脚掌）
    /// 并读取 Blender 无头导出的 27174 控制点 rest 坐标做空间哈希最近邻匹配，
    /// 将全局 VAT 顶点下标写入 UV2 (TEXCOORD1): (vid + 0.5f, 1.0f)，与 1024x1024 VAT 贴图 1:1 无损对齐。
    /// 用法：-executeMethod BinGames.EditorTools.FeatureArt.LeggedVatMergedMeshBuilder.BuildFromCommandLine
    /// </summary>
    public static class LeggedVatMergedMeshBuilder
    {
        public const string PrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_base.prefab";
        public const string VatMetaPath = "Assets/GameRes/Raw/Actor/Machine/Textures/mch_player_legged_vat_meta.json";
        public const string RestPointsJsonPath = "G:/AI-Work/Temp/art_integration/legged_vat_rest_pts.json";
        public const string OutputAssetPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_vat_merged.asset";
        public const int ExpectedPartCount = 19;
        public const int ExpectedSubMeshCount = 4;
        public const int ExpectedVatControlVertexCount = 27174;
        public const float MaxAllowedMatchErrorMeters = 0.002f;
        private const float HashCellSize = 0.005f;

        [Serializable]
        private sealed class VatPartEntry
        {
            public string name;
            public int vertexOffset;
            public int vertexCount;
        }

        [Serializable]
        private sealed class VatMetaFile
        {
            public int schemaVersion;
            public int vertexCount;
            public int frameCount;
            public float fps;
            public int vertsPerRow;
            public int rowsPerFrame;
            public VatPartEntry[] partOrder;
        }

        private sealed class RestPartData
        {
            public string Name;
            public int VertexOffset;
            public int VertexCount;
            public Vector3[] Points;
        }

        public static void BuildFromCommandLine()
        {
            if (TryBuildAndSave(out Mesh savedMesh, out string detail))
            {
                long totalTris = 0;
                for (int sm = 0; sm < savedMesh.subMeshCount; sm++)
                {
                    totalTris += savedMesh.GetIndexCount(sm) / 3;
                }
                Debug.Log($"[VAT_MERGED_MESH_OK] path={OutputAssetPath} unityVerts={savedMesh.vertexCount} subMeshes={savedMesh.subMeshCount} tris={totalTris} {detail}");
                ExitBatch(0);
            }
            else
            {
                Debug.LogError($"[VAT_MERGED_MESH_FAIL] {detail}");
                ExitBatch(1);
            }
        }

        public static bool TryBuildAndSave(out Mesh savedMesh, out string detail)
        {
            savedMesh = null;
            if (!TryBuildMergedMesh(out Mesh built, out detail))
            {
                return false;
            }

            try
            {
                Mesh existing = AssetDatabase.LoadAssetAtPath<Mesh>(OutputAssetPath);
                if (existing != null)
                {
                    EditorUtility.CopySerialized(built, existing);
                    existing.name = "mch_player_legged_vat_merged";
                    EditorUtility.SetDirty(existing);
                    UnityEngine.Object.DestroyImmediate(built);
                    savedMesh = existing;
                }
                else
                {
                    AssetDatabase.CreateAsset(built, OutputAssetPath);
                    savedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(OutputAssetPath) ?? built;
                }

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                return savedMesh != null && savedMesh.vertexCount >= ExpectedVatControlVertexCount;
            }
            catch (Exception e)
            {
                detail = $"Failed to save merged mesh asset: {e.Message}";
                if (built != null)
                {
                    UnityEngine.Object.DestroyImmediate(built);
                }
                return false;
            }
        }

        public static bool TryBuildMergedMesh(out Mesh mesh, out string detail)
        {
            mesh = null;
            detail = string.Empty;

            string metaAbs = AbsFromAsset(VatMetaPath);
            if (!File.Exists(metaAbs))
            {
                detail = $"Missing VAT metadata file: {VatMetaPath}";
                return false;
            }

            VatMetaFile meta;
            try
            {
                meta = JsonUtility.FromJson<VatMetaFile>(File.ReadAllText(metaAbs));
            }
            catch (Exception e)
            {
                detail = $"Failed to parse VAT metadata JSON: {e.Message}";
                return false;
            }

            if (meta == null || meta.partOrder == null || meta.partOrder.Length != ExpectedPartCount)
            {
                int actualParts = meta?.partOrder?.Length ?? 0;
                detail = $"Unexpected partOrder count: expected={ExpectedPartCount}, actual={actualParts}";
                return false;
            }

            if (meta.vertexCount != ExpectedVatControlVertexCount)
            {
                detail = $"Unexpected meta vertexCount: expected={ExpectedVatControlVertexCount}, actual={meta.vertexCount}";
                return false;
            }

            if (!TryLoadRestPoints(RestPointsJsonPath, out List<RestPartData> restParts, out string restErr))
            {
                detail = restErr;
                return false;
            }

            var restByName = new Dictionary<string, RestPartData>(StringComparer.Ordinal);
            for (int i = 0; i < restParts.Count; i++)
            {
                restByName[restParts[i].Name] = restParts[i];
            }

            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            if (prefab == null)
            {
                detail = $"Missing legged prefab: {PrefabPath}";
                return false;
            }

            var filtersByName = new Dictionary<string, MeshFilter>(StringComparer.Ordinal);
            MeshFilter[] allFilters = prefab.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < allFilters.Length; i++)
            {
                MeshFilter mf = allFilters[i];
                if (mf == null)
                {
                    continue;
                }
                if (filtersByName.ContainsKey(mf.name))
                {
                    detail = $"Duplicate MeshFilter name in prefab: {mf.name}";
                    return false;
                }
                filtersByName.Add(mf.name, mf);
            }

            var outVerts = new List<Vector3>(ExpectedVatControlVertexCount * 3);
            var outNormals = new List<Vector3>(ExpectedVatControlVertexCount * 3);
            var outTangents = new List<Vector4>(ExpectedVatControlVertexCount * 3);
            var outUvs = new List<Vector2>(ExpectedVatControlVertexCount * 3);
            var outUv2 = new List<Vector2>(ExpectedVatControlVertexCount * 3);
            var subMeshIndices = new List<int>[ExpectedSubMeshCount];
            for (int sm = 0; sm < ExpectedSubMeshCount; sm++)
            {
                subMeshIndices[sm] = new List<int>(ExpectedVatControlVertexCount * 2);
            }
            var uniqueVatIds = new HashSet<int>();

            int runningControlOffset = 0;
            float globalMaxMatchErr = 0f;
            int mirrorXParts = 0;
            Transform root = prefab.transform;

            for (int p = 0; p < meta.partOrder.Length; p++)
            {
                VatPartEntry part = meta.partOrder[p];
                if (part == null || string.IsNullOrEmpty(part.name))
                {
                    detail = $"Null or unnamed entry in partOrder[{p}]";
                    return false;
                }

                if (part.vertexOffset != runningControlOffset)
                {
                    detail = $"Part offset discontinuity at [{p}] {part.name}: expected={runningControlOffset}, actual={part.vertexOffset}";
                    return false;
                }

                if (!restByName.TryGetValue(part.name, out RestPartData restPart)
                    || restPart.VertexOffset != part.vertexOffset
                    || restPart.VertexCount != part.vertexCount
                    || restPart.Points.Length != part.vertexCount)
                {
                    detail = $"Rest points mismatch for part [{p}] {part.name}";
                    return false;
                }

                if (!filtersByName.TryGetValue(part.name, out MeshFilter mf) || mf.sharedMesh == null)
                {
                    detail = $"Missing MeshFilter or sharedMesh for part [{p}] {part.name} in {PrefabPath}";
                    return false;
                }

                Mesh src = mf.sharedMesh;
                Matrix4x4 partToRoot = ComputeLocalMatrixToRoot(mf.transform, root);
                Matrix4x4 normalMatrix = partToRoot.inverse.transpose;
                float handednessSign = partToRoot.determinant < 0f ? -1f : 1f;

                Vector3[] srcVerts = src.vertices;
                Vector3[] srcNormals = src.normals;
                Vector4[] srcTangents = src.tangents;
                Vector2[] srcUvs = src.uv;

                bool hasNormals = srcNormals != null && srcNormals.Length == srcVerts.Length;
                bool hasTangents = srcTangents != null && srcTangents.Length == srcVerts.Length;
                bool hasUvs = srcUvs != null && srcUvs.Length == srcVerts.Length;

                var rootVerts = new Vector3[srcVerts.Length];
                for (int i = 0; i < srcVerts.Length; i++)
                {
                    Vector3 v = partToRoot.MultiplyPoint3x4(srcVerts[i]);
                    if (!IsFinite(v))
                    {
                        detail = $"Non-finite vertex in part {part.name}[{i}]";
                        return false;
                    }
                    rootVerts[i] = v;
                }

                // 自动比对原始 (x,y,z) 与 FBX 镜像 (-x,y,z)，选择误差更小的坐标系匹配控制点
                int[] matchedDirect = MatchPartVertices(rootVerts, restPart.Points, false, out float maxErrDirect, out float avgErrDirect);
                int[] matchedMirrorX = MatchPartVertices(rootVerts, restPart.Points, true, out float maxErrMirrorX, out float avgErrMirrorX);

                bool useMirrorX = avgErrMirrorX < avgErrDirect;
                int[] matched = useMirrorX ? matchedMirrorX : matchedDirect;
                float partMaxErr = useMirrorX ? maxErrMirrorX : maxErrDirect;
                if (useMirrorX)
                {
                    mirrorXParts++;
                }

                if (partMaxErr > MaxAllowedMatchErrorMeters)
                {
                    detail = $"Match error too large on part [{p}] {part.name}: maxErr={partMaxErr:F6}m (limit={MaxAllowedMatchErrorMeters:F6}m, mirrorX={useMirrorX}, directAvg={avgErrDirect:F6}, mirrorAvg={avgErrMirrorX:F6})";
                    return false;
                }

                if (partMaxErr > globalMaxMatchErr)
                {
                    globalMaxMatchErr = partMaxErr;
                }

                int unityBaseIndex = outVerts.Count;
                for (int i = 0; i < srcVerts.Length; i++)
                {
                    outVerts.Add(rootVerts[i]);

                    Vector3 n = hasNormals ? normalMatrix.MultiplyVector(srcNormals[i]) : Vector3.up;
                    n = n.sqrMagnitude > 1e-10f ? n.normalized : Vector3.up;
                    outNormals.Add(n);

                    if (hasTangents)
                    {
                        Vector4 t = srcTangents[i];
                        Vector3 tv = partToRoot.MultiplyVector(new Vector3(t.x, t.y, t.z));
                        tv = tv.sqrMagnitude > 1e-10f ? tv.normalized : Vector3.right;
                        outTangents.Add(new Vector4(tv.x, tv.y, tv.z, t.w * handednessSign));
                    }
                    else
                    {
                        outTangents.Add(new Vector4(1f, 0f, 0f, 1f));
                    }

                    outUvs.Add(hasUvs ? srcUvs[i] : Vector2.zero);

                    int globalVid = part.vertexOffset + matched[i];
                    uniqueVatIds.Add(globalVid);
                    // UV2 (TEXCOORD1): x = 全局控制点索引 + 0.5（floor 后精确整数），y = 1.0 表示启用 UV2 寻址与 X 镜像修正
                    outUv2.Add(new Vector2(globalVid + 0.5f, 1.0f));
                }

                int targetSubMesh = ResolveSubMeshSlot(part.name);
                if (targetSubMesh < 0 || targetSubMesh >= ExpectedSubMeshCount)
                {
                    detail = $"Unrecognized part for subMesh slot: {part.name}";
                    return false;
                }

                List<int> bucketIndices = subMeshIndices[targetSubMesh];
                for (int sm = 0; sm < src.subMeshCount; sm++)
                {
                    int[] tris = src.GetTriangles(sm);
                    for (int t = 0; t < tris.Length; t++)
                    {
                        bucketIndices.Add(unityBaseIndex + tris[t]);
                    }
                }

                runningControlOffset += part.vertexCount;
            }

            if (runningControlOffset != ExpectedVatControlVertexCount)
            {
                detail = $"Control vertex total mismatch: expected={ExpectedVatControlVertexCount}, actual={runningControlOffset}";
                return false;
            }

            if (uniqueVatIds.Count != ExpectedVatControlVertexCount)
            {
                detail = $"Not all VAT control vertices mapped: expected={ExpectedVatControlVertexCount}, uniqueMapped={uniqueVatIds.Count}";
                return false;
            }

            if (outVerts.Count < ExpectedVatControlVertexCount || outUv2.Count != outVerts.Count)
            {
                detail = $"Merged vertex/uv2 buffer mismatch: verts={outVerts.Count}, uv2={outUv2.Count}";
                return false;
            }

            for (int sm = 0; sm < ExpectedSubMeshCount; sm++)
            {
                if (subMeshIndices[sm].Count == 0 || subMeshIndices[sm].Count % 3 != 0)
                {
                    detail = $"Invalid triangle index count for subMesh[{sm}]: {subMeshIndices[sm].Count}";
                    return false;
                }
            }

            var merged = new Mesh
            {
                name = "mch_player_legged_vat_merged",
                indexFormat = IndexFormat.UInt32,
                subMeshCount = ExpectedSubMeshCount,
            };
            merged.SetVertices(outVerts);
            merged.SetNormals(outNormals);
            merged.SetTangents(outTangents);
            merged.SetUVs(0, outUvs);
            merged.SetUVs(1, outUv2);
            for (int sm = 0; sm < ExpectedSubMeshCount; sm++)
            {
                merged.SetTriangles(subMeshIndices[sm], sm, false);
            }
            merged.RecalculateBounds();
            // 严禁调用 Optimize() 或任何焊接操作，保留全部硬边法线/UV 拆点、4 材质 Submesh 与 UV2 映射

            mesh = merged;
            detail = $"parts={ExpectedPartCount} subMeshes={ExpectedSubMeshCount} (hull={subMeshIndices[0].Count / 3},upper={subMeshIndices[1].Count / 3},lower={subMeshIndices[2].Count / 3},foot={subMeshIndices[3].Count / 3}) controlVerts={ExpectedVatControlVertexCount} uniqueMapped={uniqueVatIds.Count} mirrorXParts={mirrorXParts}/{ExpectedPartCount} maxErr={globalMaxMatchErr:F6}m bounds={merged.bounds.size}";
            return true;
        }

        private static int ResolveSubMeshSlot(string partName)
        {
            if (string.Equals(partName, "p_hull", StringComparison.Ordinal))
            {
                return 0;
            }
            if (partName.StartsWith("p_leg_upper_", StringComparison.Ordinal))
            {
                return 1;
            }
            if (partName.StartsWith("p_leg_lower_", StringComparison.Ordinal))
            {
                return 2;
            }
            if (partName.StartsWith("p_leg_foot_", StringComparison.Ordinal))
            {
                return 3;
            }
            return -1;
        }

        private static int[] MatchPartVertices(
            Vector3[] unityRootVerts,
            Vector3[] blenderRestVerts,
            bool mirrorX,
            out float maxErr,
            out float avgErr)
        {
            var grid = new Dictionary<Vector3Int, List<int>>(blenderRestVerts.Length);
            var refPts = new Vector3[blenderRestVerts.Length];

            for (int i = 0; i < blenderRestVerts.Length; i++)
            {
                Vector3 rp = blenderRestVerts[i];
                if (mirrorX)
                {
                    rp.x = -rp.x;
                }
                refPts[i] = rp;

                Vector3Int cell = CellOf(rp);
                if (!grid.TryGetValue(cell, out List<int> bucket))
                {
                    bucket = new List<int>(2);
                    grid.Add(cell, bucket);
                }
                bucket.Add(i);
            }

            var result = new int[unityRootVerts.Length];
            double sumErr = 0.0;
            maxErr = 0f;

            for (int i = 0; i < unityRootVerts.Length; i++)
            {
                Vector3 q = unityRootVerts[i];
                Vector3Int c = CellOf(q);
                int bestIdx = -1;
                float bestSq = float.MaxValue;

                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            var key = new Vector3Int(c.x + dx, c.y + dy, c.z + dz);
                            if (!grid.TryGetValue(key, out List<int> bucket))
                            {
                                continue;
                            }
                            for (int b = 0; b < bucket.Count; b++)
                            {
                                int idx = bucket[b];
                                float sq = (refPts[idx] - q).sqrMagnitude;
                                if (sq < bestSq)
                                {
                                    bestSq = sq;
                                    bestIdx = idx;
                                }
                            }
                        }
                    }
                }

                // 若 3x3x3 邻域未命中，兜底全量扫描本部件（正常情况不触发）
                if (bestIdx < 0)
                {
                    for (int j = 0; j < refPts.Length; j++)
                    {
                        float sq = (refPts[j] - q).sqrMagnitude;
                        if (sq < bestSq)
                        {
                            bestSq = sq;
                            bestIdx = j;
                        }
                    }
                }

                float err = Mathf.Sqrt(bestSq);
                if (err > maxErr)
                {
                    maxErr = err;
                }
                sumErr += err;
                result[i] = bestIdx;
            }

            avgErr = unityRootVerts.Length > 0 ? (float)(sumErr / unityRootVerts.Length) : 0f;
            return result;
        }

        private static Vector3Int CellOf(Vector3 p)
        {
            return new Vector3Int(
                Mathf.FloorToInt(p.x / HashCellSize),
                Mathf.FloorToInt(p.y / HashCellSize),
                Mathf.FloorToInt(p.z / HashCellSize));
        }

        // 轻量解析二维坐标 JSON 数组（Unity JsonUtility 不支持 float[][] 反序列化）
        private static bool TryLoadRestPoints(string absPath, out List<RestPartData> parts, out string error)
        {
            parts = null;
            error = string.Empty;

            if (!File.Exists(absPath))
            {
                error = $"Missing Blender rest points JSON: {absPath}";
                return false;
            }

            string text = File.ReadAllText(absPath);
            parts = new List<RestPartData>(ExpectedPartCount);
            int pos = 0;
            int orderKey = text.IndexOf("\"partOrder\"", pos, StringComparison.Ordinal);
            if (orderKey < 0)
            {
                error = "Missing partOrder in rest points JSON";
                return false;
            }

            pos = text.IndexOf('[', orderKey);
            if (pos < 0)
            {
                error = "Invalid partOrder array in rest points JSON";
                return false;
            }
            pos++;

            while (pos < text.Length)
            {
                SkipWs(text, ref pos);
                if (pos >= text.Length)
                {
                    break;
                }
                if (text[pos] == ']')
                {
                    break;
                }
                if (text[pos] == ',')
                {
                    pos++;
                    continue;
                }
                if (text[pos] != '{')
                {
                    error = $"Expected '{{' at offset {pos} in rest points JSON";
                    return false;
                }

                int objEnd = FindMatchingBrace(text, pos, '{', '}');
                if (objEnd < 0)
                {
                    error = $"Unclosed object at offset {pos} in rest points JSON";
                    return false;
                }

                string objStr = text.Substring(pos, objEnd - pos + 1);
                if (!TryParseRestPart(objStr, out RestPartData pd, out error))
                {
                    return false;
                }
                parts.Add(pd);
                pos = objEnd + 1;
            }

            if (parts.Count != ExpectedPartCount)
            {
                error = $"Unexpected rest parts count: expected={ExpectedPartCount}, actual={parts.Count}";
                return false;
            }

            return true;
        }

        private static bool TryParseRestPart(string objStr, out RestPartData data, out string error)
        {
            data = null;
            error = string.Empty;

            if (!TryExtractString(objStr, "\"name\"", out string name)
                || !TryExtractInt(objStr, "\"vertexOffset\"", out int offset)
                || !TryExtractInt(objStr, "\"vertexCount\"", out int count))
            {
                error = "Failed to parse rest part header fields";
                return false;
            }

            int ptsKey = objStr.IndexOf("\"points\"", StringComparison.Ordinal);
            if (ptsKey < 0)
            {
                error = $"Missing points array for part {name}";
                return false;
            }

            int arrStart = objStr.IndexOf('[', ptsKey);
            int arrEnd = arrStart >= 0 ? FindMatchingBrace(objStr, arrStart, '[', ']') : -1;
            if (arrStart < 0 || arrEnd < 0)
            {
                error = $"Invalid points array for part {name}";
                return false;
            }

            var points = new Vector3[count];
            int pIdx = 0;
            int i = arrStart + 1;
            while (i < arrEnd)
            {
                int vStart = objStr.IndexOf('[', i);
                if (vStart < 0 || vStart >= arrEnd)
                {
                    break;
                }
                int vEnd = objStr.IndexOf(']', vStart + 1);
                if (vEnd < 0 || vEnd > arrEnd)
                {
                    error = $"Unclosed point tuple in part {name}";
                    return false;
                }

                if (pIdx >= count)
                {
                    error = $"More points than declared vertexCount={count} in part {name}";
                    return false;
                }

                string tuple = objStr.Substring(vStart + 1, vEnd - vStart - 1);
                string[] comps = tuple.Split(',');
                if (comps.Length != 3
                    || !float.TryParse(comps[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    || !float.TryParse(comps[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                    || !float.TryParse(comps[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    error = $"Invalid float tuple '{tuple}' in part {name}[{pIdx}]";
                    return false;
                }

                points[pIdx++] = new Vector3(x, y, z);
                i = vEnd + 1;
            }

            if (pIdx != count)
            {
                error = $"Point count mismatch in part {name}: expected={count}, parsed={pIdx}";
                return false;
            }

            data = new RestPartData
            {
                Name = name,
                VertexOffset = offset,
                VertexCount = count,
                Points = points,
            };
            return true;
        }

        private static bool TryExtractString(string s, string key, out string val)
        {
            val = null;
            int k = s.IndexOf(key, StringComparison.Ordinal);
            if (k < 0) return false;
            int colon = s.IndexOf(':', k + key.Length);
            if (colon < 0) return false;
            int q1 = s.IndexOf('"', colon + 1);
            if (q1 < 0) return false;
            int q2 = s.IndexOf('"', q1 + 1);
            if (q2 < 0) return false;
            val = s.Substring(q1 + 1, q2 - q1 - 1);
            return true;
        }

        private static bool TryExtractInt(string s, string key, out int val)
        {
            val = 0;
            int k = s.IndexOf(key, StringComparison.Ordinal);
            if (k < 0) return false;
            int colon = s.IndexOf(':', k + key.Length);
            if (colon < 0) return false;
            int i = colon + 1;
            SkipWs(s, ref i);
            int start = i;
            if (i < s.Length && s[i] == '-') i++;
            while (i < s.Length && char.IsDigit(s[i])) i++;
            return int.TryParse(s.Substring(start, i - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
        }

        private static void SkipWs(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        }

        private static int FindMatchingBrace(string s, int start, char open, char close)
        {
            int depth = 0;
            for (int i = start; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == open) depth++;
                else if (ch == close)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static Matrix4x4 ComputeLocalMatrixToRoot(Transform node, Transform root)
        {
            Matrix4x4 m = Matrix4x4.identity;
            Transform cur = node;
            while (cur != null && cur != root)
            {
                m = Matrix4x4.TRS(cur.localPosition, cur.localRotation, cur.localScale) * m;
                cur = cur.parent;
            }
            return m;
        }

        private static bool IsFinite(Vector3 v)
        {
            return !(float.IsNaN(v.x) || float.IsInfinity(v.x)
                     || float.IsNaN(v.y) || float.IsInfinity(v.y)
                     || float.IsNaN(v.z) || float.IsInfinity(v.z));
        }

        private static string AbsFromAsset(string assetPath)
        {
            string p = (assetPath ?? string.Empty).Replace('\\', '/');
            string proj = Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty;
            return Path.GetFullPath(Path.Combine(proj, p));
        }

        private static void ExitBatch(int code)
        {
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(code);
            }
        }
    }
}
