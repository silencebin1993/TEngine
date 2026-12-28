using System;
using System.Collections.Generic;
using GameLogic.ArtBinding;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>单个 Prefab 抽取的全部 MeshFilter 部件及相对根矩阵快照（供后续 GPU Instancing 消费）。</summary>
    public sealed class ArtMeshPart
    {
        public readonly string NodeName;
        public readonly Mesh Mesh;
        public readonly Material[] Materials;
        public readonly Matrix4x4 RootLocalMatrix;
        public readonly bool IsTopFiller;
        public readonly string JointName;

        public ArtMeshPart(
            string nodeName,
            Mesh mesh,
            Material[] materials,
            Matrix4x4 rootLocalMatrix,
            bool isTopFiller,
            string jointName)
        {
            NodeName = nodeName ?? string.Empty;
            Mesh = mesh;
            Materials = materials ?? Array.Empty<Material>();
            RootLocalMatrix = rootLocalMatrix;
            IsTopFiller = isTopFiller;
            JointName = jointName ?? string.Empty;
        }
    }

    /// <summary>复用 <see cref="FeatureArtPrefabBlueprint"/> 抽取并缓存 Prefab 全部 MeshFilter 部件（PL-ART-01）。</summary>
    public sealed class ArtMeshParts
    {
        private static readonly Dictionary<int, ArtMeshParts> Cache = new Dictionary<int, ArtMeshParts>();

        public string Location { get; }
        public ArtMeshPart[] Parts { get; }
        public int Count => Parts.Length;
        public FeatureArtPrefabBlueprint Blueprint { get; }

        private ArtMeshParts(string location, FeatureArtPrefabBlueprint blueprint, ArtMeshPart[] parts)
        {
            Location = location ?? string.Empty;
            Blueprint = blueprint;
            Parts = parts;
        }

        public static bool TryGetParts(string location, GameObject prefab, out ArtMeshParts result, out string error)
        {
            if (prefab == null)
            {
                result = null;
                error = $"Prefab is null ({location})";
                return false;
            }

            int id = prefab.GetInstanceID();
            if (Cache.TryGetValue(id, out ArtMeshParts cached))
            {
                result = cached;
                error = null;
                return true;
            }

            FeatureArtPrefabBlueprint blueprint = FeatureArtPrefabBlueprint.FromPrefab(location, prefab, null, out error);
            if (blueprint == null)
            {
                result = null;
                return false;
            }

            var list = new ArtMeshPart[blueprint.Parts.Count];
            for (int i = 0; i < blueprint.Parts.Count; i++)
            {
                PartEntry p = blueprint.Parts[i];
                list[i] = new ArtMeshPart(
                    p.NodeName,
                    p.Mesh,
                    p.Materials,
                    p.RootLocalMatrix,
                    p.IsTopFiller,
                    p.JointName);
            }

            result = new ArtMeshParts(location, blueprint, list);
            Cache[id] = result;
            return true;
        }

        public static void ClearCache()
        {
            Cache.Clear();
        }
    }
}
