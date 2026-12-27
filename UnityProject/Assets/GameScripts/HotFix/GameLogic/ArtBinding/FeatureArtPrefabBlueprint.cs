using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameLogic.ArtBinding
{
    /// <summary>多部件 Prefab 的单个网格部件描述。</summary>
    public sealed class PartEntry
    {
        public readonly string NodeName;
        public readonly string ParentNodeName;
        /// <summary>最近祖先 PartEntry 在 <see cref="FeatureArtPrefabBlueprint.Parts"/> 中的索引；无父部件时为 -1。</summary>
        public readonly int ParentIndex;
        public readonly Mesh Mesh;
        public readonly Material[] Materials;
        public readonly Vector3 LocalPosition;
        public readonly Quaternion LocalRotation;
        public readonly Vector3 LocalScale;
        public readonly Matrix4x4 RootLocalMatrix;
        public readonly bool IsTopFiller;
        /// <summary>最近祖先关节点（<c>j_*</c>）名称；直接挂在根或主壳下为空串。</summary>
        public readonly string JointName;

        public PartEntry(
            string nodeName,
            string parentNodeName,
            int parentIndex,
            Mesh mesh,
            Material[] materials,
            Vector3 localPosition,
            Quaternion localRotation,
            Vector3 localScale,
            Matrix4x4 rootLocalMatrix,
            bool isTopFiller,
            string jointName)
        {
            NodeName = nodeName ?? "";
            ParentNodeName = parentNodeName ?? "";
            ParentIndex = parentIndex;
            Mesh = mesh;
            Materials = materials ?? Array.Empty<Material>();
            LocalPosition = localPosition;
            LocalRotation = localRotation;
            LocalScale = localScale;
            RootLocalMatrix = rootLocalMatrix;
            IsTopFiller = isTopFiller;
            JointName = jointName ?? "";
        }
    }

    /// <summary>多部件 Prefab 的活动关节点描述（<c>j_*</c>）。</summary>
    public sealed class JointEntry
    {
        public readonly string Name;
        public readonly string ParentNodeName;
        /// <summary>最近祖先 JointEntry 在 <see cref="FeatureArtPrefabBlueprint.Joints"/> 中的索引；无父关节时为 -1。</summary>
        public readonly int ParentIndex;
        public readonly Vector3 LocalPosition;
        public readonly Quaternion LocalRotation;
        public readonly Vector3 LocalScale;
        public readonly Matrix4x4 RootLocalMatrix;

        public JointEntry(
            string name,
            string parentNodeName,
            int parentIndex,
            Vector3 localPosition,
            Quaternion localRotation,
            Vector3 localScale,
            Matrix4x4 rootLocalMatrix)
        {
            Name = name ?? "";
            ParentNodeName = parentNodeName ?? "";
            ParentIndex = parentIndex;
            LocalPosition = localPosition;
            LocalRotation = localRotation;
            LocalScale = localScale;
            RootLocalMatrix = rootLocalMatrix;
        }
    }

    /// <summary>多部件 Prefab 的挂点描述（<c>skt_*</c>）。</summary>
    public sealed class SocketEntry
    {
        public readonly string Name;
        public readonly string ParentNodeName;
        public readonly Vector3 LocalPosition;
        public readonly Quaternion LocalRotation;
        public readonly Matrix4x4 RootLocalMatrix;

        public SocketEntry(
            string name,
            string parentNodeName,
            Vector3 localPosition,
            Quaternion localRotation,
            Matrix4x4 rootLocalMatrix)
        {
            Name = name ?? "";
            ParentNodeName = parentNodeName ?? "";
            LocalPosition = localPosition;
            LocalRotation = localRotation;
            RootLocalMatrix = rootLocalMatrix;
        }
    }

    /// <summary>运行期与编辑器共用的多部件 Prefab 蓝图数据底座。
    /// 直接从尚未实例化的 Prefab 资源抽取层级、部件、关节、挂点与根空间包围盒，避免散落手写遍历。</summary>
    public sealed class FeatureArtPrefabBlueprint
    {
        public string Location { get; }
        public IReadOnlyList<PartEntry> Parts { get; }
        public IReadOnlyList<JointEntry> Joints { get; }
        public IReadOnlyList<SocketEntry> Sockets { get; }
        public PartEntry PrimaryPart { get; }
        public int TotalTriangles { get; }
        public float UnitScaleMul { get; }
        public Bounds CombinedBounds { get; }

        private readonly Dictionary<string, SocketEntry> _socketMap;
        private readonly Dictionary<string, JointEntry> _jointMap;

        private FeatureArtPrefabBlueprint(
            string location,
            List<PartEntry> parts,
            List<JointEntry> joints,
            List<SocketEntry> sockets,
            PartEntry primaryPart,
            int totalTriangles,
            float unitScaleMul,
            Bounds combinedBounds)
        {
            Location = location ?? "";
            Parts = parts;
            Joints = joints;
            Sockets = sockets;
            PrimaryPart = primaryPart;
            TotalTriangles = totalTriangles;
            UnitScaleMul = unitScaleMul;
            CombinedBounds = combinedBounds;

            _socketMap = new Dictionary<string, SocketEntry>(sockets.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < sockets.Count; i++)
            {
                _socketMap[sockets[i].Name] = sockets[i];
            }

            _jointMap = new Dictionary<string, JointEntry>(joints.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < joints.Count; i++)
            {
                _jointMap[joints[i].Name] = joints[i];
            }
        }

        public bool TryGetSocket(string name, out SocketEntry socket)
        {
            if (string.IsNullOrEmpty(name))
            {
                socket = null;
                return false;
            }

            return _socketMap.TryGetValue(name, out socket);
        }

        public bool TryGetJoint(string name, out JointEntry joint)
        {
            if (string.IsNullOrEmpty(name))
            {
                joint = null;
                return false;
            }

            return _jointMap.TryGetValue(name, out joint);
        }

        /// <summary>共享解析与校验工厂：不 Instantiate，直接读取 Prefab 层级构建蓝图并拦截坏网格/负缩放/缺失材质/非法着色器。</summary>
        public static FeatureArtPrefabBlueprint FromPrefab(
            string location,
            GameObject prefab,
            Func<Shader, bool> shaderValidator,
            out string error)
        {
            error = null;
            if (prefab == null)
            {
                error = $"Prefab 为空（location={location}）。";
                return null;
            }

            var parts = new List<PartEntry>();
            var joints = new List<JointEntry>();
            var sockets = new List<SocketEntry>();
            var seenJoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSockets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var rootTransform = prefab.transform;
            if (!VisitNode(
                    rootTransform,
                    rootTransform,
                    Matrix4x4.identity,
                    parentPartIndex: -1,
                    parentJointIndex: -1,
                    activeJointName: "",
                    shaderValidator,
                    parts,
                    joints,
                    sockets,
                    seenJoints,
                    seenSockets,
                    out error))
            {
                return null;
            }

            if (parts.Count == 0)
            {
                error = $"Prefab（{location}）不包含任何有效 MeshFilter 部件。";
                return null;
            }

            PartEntry primaryPart = null;
            int totalTriangles = 0;
            bool hasBounds = false;
            var combined = new Bounds();

            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                if (primaryPart == null ||
                    (!string.Equals(primaryPart.NodeName, "p_hull", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(part.NodeName, "p_hull", StringComparison.OrdinalIgnoreCase)))
                {
                    primaryPart = part;
                }

                totalTriangles += CountMeshTriangles(part.Mesh);
                EncapsulateTransformedBounds(ref hasBounds, ref combined, part.Mesh.bounds, part.RootLocalMatrix);
            }

            float maxExtent = Mathf.Max(combined.extents.x, Mathf.Max(combined.extents.y, combined.extents.z));
            float unitScaleMul = (!hasBounds || maxExtent < 1e-5f)
                ? 1f
                : FeatureArtVisualBinder.UnitMeshRadius / maxExtent;

            return new FeatureArtPrefabBlueprint(
                location,
                parts,
                joints,
                sockets,
                primaryPart,
                totalTriangles,
                unitScaleMul,
                hasBounds ? combined : new Bounds(Vector3.zero, Vector3.zero));
        }

        private static bool VisitNode(
            Transform node,
            Transform root,
            Matrix4x4 parentRootMatrix,
            int parentPartIndex,
            int parentJointIndex,
            string activeJointName,
            Func<Shader, bool> shaderValidator,
            List<PartEntry> parts,
            List<JointEntry> joints,
            List<SocketEntry> sockets,
            HashSet<string> seenJoints,
            HashSet<string> seenSockets,
            out string error)
        {
            error = null;
            bool isRoot = node == root;
            Vector3 rawScale = node.localScale;
            if (rawScale.x < 0f || rawScale.y < 0f || rawScale.z < 0f)
            {
                error = $"节点 {node.name} 存在负缩放：{rawScale.ToString("F4")}。";
                return false;
            }

            Vector3 localPos = isRoot ? Vector3.zero : node.localPosition;
            Quaternion localRot = isRoot ? Quaternion.identity : node.localRotation;
            Vector3 localScale = isRoot ? Vector3.one : rawScale;

            Matrix4x4 rootLocalMatrix = isRoot
                ? Matrix4x4.identity
                : parentRootMatrix * Matrix4x4.TRS(localPos, localRot, localScale);
            string parentNodeName = (isRoot || node.parent == null || node.parent == root) ? "" : node.parent.name;

            int nextPartIndex = parentPartIndex;
            int nextJointIndex = parentJointIndex;
            string nextJointName = activeJointName;

            if (!isRoot && node.name.StartsWith("j_", StringComparison.OrdinalIgnoreCase))
            {
                if (!seenJoints.Add(node.name))
                {
                    error = $"发现重复关节点名称：{node.name}。";
                    return false;
                }

                nextJointIndex = joints.Count;
                nextJointName = node.name;
                joints.Add(new JointEntry(
                    node.name,
                    parentNodeName,
                    parentJointIndex,
                    localPos,
                    localRot,
                    localScale,
                    rootLocalMatrix));
            }
            else if (!isRoot && node.name.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
            {
                if (!seenSockets.Add(node.name))
                {
                    error = $"发现重复挂点名称：{node.name}。";
                    return false;
                }

                sockets.Add(new SocketEntry(
                    node.name,
                    parentNodeName,
                    localPos,
                    localRot,
                    rootLocalMatrix));
            }

            var filter = node.GetComponent<MeshFilter>();
            if (filter != null)
            {
                if (filter.sharedMesh == null)
                {
                    error = $"节点 {node.name} 的 MeshFilter.sharedMesh 为空。";
                    return false;
                }

                var renderer = node.GetComponent<MeshRenderer>();
                if (renderer == null)
                {
                    error = $"节点 {node.name} 缺少 MeshRenderer 组件。";
                    return false;
                }

                var sharedMats = renderer.sharedMaterials;
                if (sharedMats == null || sharedMats.Length == 0)
                {
                    error = $"节点 {node.name} 缺少材质（sharedMaterials 为空）。";
                    return false;
                }

                var copiedMats = new Material[sharedMats.Length];
                for (int i = 0; i < sharedMats.Length; i++)
                {
                    var mat = sharedMats[i];
                    if (mat == null)
                    {
                        error = $"节点 {node.name} 第 {i} 号材质槽为空。";
                        return false;
                    }

                    var shader = mat.shader;
                    if (shader == null || string.Equals(shader.name, "Hidden/InternalErrorShader", StringComparison.Ordinal))
                    {
                        error = $"节点 {node.name} 材质 {mat.name} 着色器缺失或报错。";
                        return false;
                    }

                    if (shaderValidator != null && !shaderValidator(shader))
                    {
                        error = $"节点 {node.name} 材质 {mat.name} 使用了不受允许的着色器：{shader.name}。";
                        return false;
                    }

                    copiedMats[i] = mat;
                }

                bool isTopFiller = node.name.StartsWith("p_filler", StringComparison.OrdinalIgnoreCase)
                                   || node.name.IndexOf("top_filler", StringComparison.OrdinalIgnoreCase) >= 0;
                nextPartIndex = parts.Count;
                parts.Add(new PartEntry(
                    node.name,
                    parentNodeName,
                    parentPartIndex,
                    filter.sharedMesh,
                    copiedMats,
                    localPos,
                    localRot,
                    localScale,
                    rootLocalMatrix,
                    isTopFiller,
                    nextJointName));
            }

            for (int i = 0; i < node.childCount; i++)
            {
                if (!VisitNode(
                        node.GetChild(i),
                        root,
                        rootLocalMatrix,
                        nextPartIndex,
                        nextJointIndex,
                        nextJointName,
                        shaderValidator,
                        parts,
                        joints,
                        sockets,
                        seenJoints,
                        seenSockets,
                        out error))
                {
                    return false;
                }
            }

            return true;
        }

        private static int CountMeshTriangles(Mesh mesh)
        {
            if (mesh == null)
            {
                return 0;
            }

            int subCount = mesh.subMeshCount;
            int total = 0;
            for (int s = 0; s < subCount; s++)
            {
                total += (int)(mesh.GetIndexCount(s) / 3);
            }

            return total;
        }

        private static void EncapsulateTransformedBounds(ref bool hasBounds, ref Bounds target, Bounds localBounds, Matrix4x4 matrix)
        {
            Vector3 c = localBounds.center;
            Vector3 e = localBounds.extents;
            for (int ix = -1; ix <= 1; ix += 2)
            {
                for (int iy = -1; iy <= 1; iy += 2)
                {
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        Vector3 corner = new Vector3(c.x + ix * e.x, c.y + iy * e.y, c.z + iz * e.z);
                        Vector3 transformed = matrix.MultiplyPoint3x4(corner);
                        if (!hasBounds)
                        {
                            target = new Bounds(transformed, Vector3.zero);
                            hasBounds = true;
                        }
                        else
                        {
                            target.Encapsulate(transformed);
                        }
                    }
                }
            }
        }
    }
}
