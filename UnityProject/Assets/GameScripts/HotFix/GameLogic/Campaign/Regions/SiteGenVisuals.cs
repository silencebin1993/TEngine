using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign.WorldSim;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using UnityEngine;

namespace GameLogic.Campaign.Regions
{
    /// <summary>
    /// FG9-ACT1-01：远征地点里生成内容的表现层（关闭 pl.art 时保持最简占位合并网格；开启时替换为正式 3D 悬崖/废墟批绘与阵营驻军据点，
    /// 保留水面、熔渣热区与红圈，离开观察或同步重建时成对释放全部引用）。
    /// </summary>
    public static class SiteGenVisuals
    {
        public const string RootName = "[SiteGenContent]";
        private const string CliffAssetLocation = "env_prop_cliff";
        private const string RuinAssetLocation = "env_prop_ruin";

        private static Mesh _cube;
        private static Mesh _cylinder;

        /// <summary>自检读点：上一次建了几个障碍 / 碎石 / 驻军标记 / 热区。</summary>
        public static int LastObstacles { get; private set; }
        public static int LastRubble { get; private set; }
        public static int LastGarrisonMarkers { get; private set; }
        public static int LastSlagDiscs { get; private set; }

        public static string ResolveOutpostLocation(string territoryId)
        {
            switch (territoryId)
            {
                case "foundry":
                    return "env_prop_outpost_foundry";
                case "silent":
                    return "env_prop_outpost_silent";
                case "pristine":
                    return "env_prop_outpost_pristine";
                case "overclocked":
                case "cinder":
                    return "env_prop_outpost_overclocked";
                case "white_tide":
                case "whitetide":
                    return "env_prop_outpost_whitetide";
                default:
                    return "env_prop_outpost_foundry";
            }
        }

        public static GameObject Build(Transform parent, CampaignState s, SiteGenContent c)
        {
            if (parent == null || c == null)
            {
                return null;
            }
            EnsureMeshes();
            var root = new GameObject(RootName);
            root.transform.SetParent(parent, false);

            var cliff = new List<Matrix4x4>(c.Obstacles.Count);
            var cliffArt = new List<Matrix4x4>(c.Obstacles.Count);
            var water = new List<Matrix4x4>(c.Obstacles.Count);
            for (int i = 0; i < c.Obstacles.Count; i++)
            {
                Vector3 o = c.Obstacles[i];
                bool isWater = Grid.GridContent.TerrainByCode(c.ObstacleTerrain[i])?.Id == "water";
                float d = o.z * 2f;
                if (isWater)
                {
                    water.Add(Matrix4x4.TRS(new Vector3(o.x, 0.02f, o.y), Quaternion.identity, new Vector3(d, 0.04f, d)));
                }
                else
                {
                    cliff.Add(Matrix4x4.TRS(new Vector3(o.x, 1.1f, o.y), Quaternion.identity, new Vector3(d, 2.2f, d)));
                    float yaw = (o.x * 31f + o.y * 19f) % 360f;
                    float scale = Mathf.Max(0.5f, d / 1.6f); // env_prop_cliff 原生约 1.60×1.58×1.15m，底面 y=0
                    cliffArt.Add(Matrix4x4.TRS(
                        new Vector3(o.x, 0f, o.y),
                        Quaternion.Euler(0f, yaw, 0f) * ArtViewFactory.ModelForwardAlignment,
                        Vector3.one * scale));
                }
            }
            var rubble = new List<Matrix4x4>(c.Rubble.Count);
            var rubbleArt = new List<Matrix4x4>(c.Rubble.Count);
            foreach (Vector2 p in c.Rubble)
            {
                float yaw = (p.x * 37f + p.y * 17f) % 90f;
                rubble.Add(Matrix4x4.TRS(new Vector3(p.x, 0.25f, p.y), Quaternion.Euler(0f, yaw, 0f), new Vector3(1.4f, 0.5f, 1.1f)));
                rubbleArt.Add(Matrix4x4.TRS(
                    new Vector3(p.x, 0f, p.y),
                    Quaternion.Euler(0f, yaw, 0f) * ArtViewFactory.ModelForwardAlignment,
                    Vector3.one * 0.78f)); // env_prop_ruin 原生约 1.60×1.57×1.04m，底面 y=0
            }
            GameObject cliffsGo = Merged(root.transform, "Cliffs", _cube, cliff, new Color(0.23f, 0.2f, 0.18f), addMeshCollider: true);
            Merged(root.transform, "Water", _cube, water, new Color(0.24f, 0.47f, 0.7f));
            GameObject rubbleGo = Merged(root.transform, "Rubble", _cube, rubble, new Color(0.48f, 0.48f, 0.45f), addMeshCollider: true);

            SiteGenMarkerStamp stamp = root.AddComponent<SiteGenMarkerStamp>();
            stamp.Routed = SiteGarrisonService.RoutedGarrisons;
            BuildGarrisonMarkers(root.transform, s, c, stamp);

            if (PresentationArt.IsEnabled && (cliffArt.Count > 0 || rubbleArt.Count > 0))
            {
                SiteGenInstancedArt instanced = root.AddComponent<SiteGenInstancedArt>();
                instanced.Init(cliffArt, rubbleArt, cliffsGo, rubbleGo, CliffAssetLocation, RuinAssetLocation);
            }

            var slag = new List<Matrix4x4>(c.SlagZones.Count);
            foreach (Vector3 z in c.SlagZones)
            {
                slag.Add(Matrix4x4.TRS(new Vector3(z.x, 0.025f, z.y), Quaternion.identity, new Vector3(z.z * 2f, 0.02f, z.z * 2f)));
            }
            Merged(root.transform, "SlagHeat", _cylinder, slag, new Color(0.95f, 0.45f, 0.1f, 0.4f));

            LastObstacles = cliff.Count + water.Count;
            LastRubble = rubble.Count;
            LastSlagDiscs = slag.Count;
            return root;
        }

        /// <summary>驻军标记（红圈 + 立柱；开启正式美术时叠装阵营 3D 据点并隐藏立柱）。</summary>
        private static void BuildGarrisonMarkers(Transform root, CampaignState s, SiteGenContent c, SiteGenMarkerStamp stamp)
        {
            var rings = new List<Matrix4x4>(c.Garrisons.Count);
            var posts = new List<Matrix4x4>(c.Garrisons.Count);
            var aliveGarrisons = new List<SiteGarrisonPoint>(c.Garrisons.Count);
            foreach (SiteGarrisonPoint g in c.Garrisons)
            {
                OutpostRecord o = WorldOutpostSystem.Find(s, g.OutpostId);
                if (o != null && o.Destroyed)
                {
                    continue; // 已摧毁的据点不画驻军标记（地上的废料与残骸照常）
                }
                rings.Add(Matrix4x4.TRS(new Vector3(g.Local.x, 0.03f, g.Local.y), Quaternion.identity, new Vector3(7f, 0.03f, 7f)));
                posts.Add(Matrix4x4.TRS(new Vector3(g.Local.x, 1.6f, g.Local.y), Quaternion.identity, new Vector3(0.5f, 1.6f, 0.5f)));
                aliveGarrisons.Add(g);
            }
            Merged(root, "GarrisonRings", _cylinder, rings, new Color(0.75f, 0.2f, 0.18f, 0.45f));
            GameObject postsGo = Merged(root, "GarrisonPosts", _cube, posts, c.TerritoryId == "foundry" ? new Color(0.71f, 0.4f, 0.11f) : new Color(0.49f, 0.56f, 0.64f));
            LastGarrisonMarkers = rings.Count;

            if (stamp != null && PresentationArt.IsEnabled && aliveGarrisons.Count > 0)
            {
                string outpostLocation = ResolveOutpostLocation(c.TerritoryId);
                var container = new GameObject("GarrisonOutposts");
                container.transform.SetParent(root, false);
                stamp.OutpostContainer = container;

                for (int i = 0; i < aliveGarrisons.Count; i++)
                {
                    SiteGarrisonPoint g = aliveGarrisons[i];
                    var node = new GameObject("Outpost_" + g.OutpostId);
                    node.transform.SetParent(container.transform, false);
                    node.transform.localPosition = new Vector3(g.Local.x, 0f, g.Local.y);
                    node.transform.localRotation = Quaternion.identity;
                    node.transform.localScale = Vector3.one;
                    stamp.OutpostNodes.Add(node);
                    float yaw = (g.Local.x * 23f + g.Local.y * 41f) % 360f;
                    DressOutpostAsync(node, outpostLocation, yaw, stamp, container, postsGo).Forget();
                }
            }
        }

        private static async UniTaskVoid DressOutpostAsync(
            GameObject node,
            string assetLocation,
            float yawDeg,
            SiteGenMarkerStamp stamp,
            GameObject container,
            GameObject postsGo)
        {
            ArtInstanceHandle handle = await ArtViewFactory.DressAsync(
                node,
                "env",
                assetLocation,
                ArtAnchorLayout.TurretHead,
                directBaseLocation: assetLocation,
                visualScale: 1f,
                visualYawDeg: yawDeg);

            if (handle == null || !handle.HasActiveArt)
            {
                return;
            }

            if (postsGo != null && stamp != null && ReferenceEquals(stamp.OutpostContainer, container))
            {
                postsGo.SetActive(false);
            }
        }

        /// <summary>
        /// 修复轮（第 1 轮审查 P2）：观察中摧毁了驻军据点，红圈 / 立柱 / 3D 据点当场消失——地点控制器每帧调用；
        /// 只有“地点驻军被摧毁”计数变了才重建这两样（O(驻军据点数)），其余帧 O(1)。
        /// </summary>
        public static void SyncGarrisonMarkers(Transform parent, CampaignState s, SiteGenContent c)
        {
            if (parent == null || c == null || s == null)
            {
                return;
            }
            Transform root = parent.Find(RootName);
            SiteGenMarkerStamp stamp = root != null ? root.GetComponent<SiteGenMarkerStamp>() : null;
            if (stamp == null || stamp.Routed == SiteGarrisonService.RoutedGarrisons)
            {
                return;
            }
            stamp.Routed = SiteGarrisonService.RoutedGarrisons;
            stamp.UndressOutposts();
            foreach (string name in new[] { "GarrisonRings", "GarrisonPosts" })
            {
                Transform old = root.Find(name);
                if (old != null)
                {
                    UnityObjects.Release(old.gameObject);
                }
            }
            EnsureMeshes();
            BuildGarrisonMarkers(root, s, c, stamp);
        }

        private static GameObject Merged(Transform parent, string name, Mesh unit, List<Matrix4x4> items, Color color, bool addMeshCollider = false)
        {
            if (items.Count == 0 || unit == null)
            {
                return null;
            }
            var ci = new CombineInstance[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                ci[i] = new CombineInstance { mesh = unit, transform = items[i] };
            }
            var mesh = new Mesh { name = "SiteGen_" + name };
            if (items.Count * unit.vertexCount > 65000)
            {
                mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            }
            mesh.CombineMeshes(ci, true, true);
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>().sharedMaterial = ViewMaterials.Standard(color);
            if (addMeshCollider && mesh.vertexCount > 0)
            {
                go.AddComponent<MeshCollider>().sharedMesh = mesh;
            }
            go.AddComponent<SiteGenOwnedMesh>().Mesh = mesh;
            return go;
        }

        private static void EnsureMeshes()
        {
            if (_cube == null)
            {
                GameObject c = GameObject.CreatePrimitive(PrimitiveType.Cube);
                _cube = c.GetComponent<MeshFilter>().sharedMesh;
                UnityObjects.Release(c);
            }
            if (_cylinder == null)
            {
                GameObject c = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                _cylinder = c.GetComponent<MeshFilter>().sharedMesh;
                UnityObjects.Release(c);
            }
        }
    }

    /// <summary>驻军标记是按哪一次“地点驻军被摧毁”计数画的，并负责销毁/重建时成对卸载全部 3D 据点。</summary>
    public sealed class SiteGenMarkerStamp : MonoBehaviour
    {
        public int Routed;
        public GameObject OutpostContainer;
        public readonly List<GameObject> OutpostNodes = new List<GameObject>(8);

        public void UndressOutposts()
        {
            for (int i = 0; i < OutpostNodes.Count; i++)
            {
                GameObject node = OutpostNodes[i];
                if (node != null)
                {
                    ArtViewFactory.Undress(node);
                }
            }
            OutpostNodes.Clear();
            if (OutpostContainer != null)
            {
                UnityObjects.Release(OutpostContainer);
                OutpostContainer = null;
            }
        }

        private void OnDestroy()
        {
            UndressOutposts();
        }
    }

    /// <summary>悬崖与废墟碎石的正式 3D GPU Instancing 批绘组件（零碰撞体、1023 分批、离开观察 100% 释放）。</summary>
    public sealed class SiteGenInstancedArt : MonoBehaviour
    {
        private const int MaxBatchSize = 1023;

        private sealed class Bucket
        {
            public string Location;
            public GameObject Prefab;
            public ArtMeshParts Parts;
            public Matrix4x4[] BaseMatrices;
            public GameObject PlaceholderGo;
            public bool Ready;
        }

        private readonly List<Bucket> _buckets = new List<Bucket>(2);
        private readonly Matrix4x4[] _scratch = new Matrix4x4[MaxBatchSize];
        private IArtAssetSource _source;
        private int _generation;
        private bool _released;

        public int ReadyCliffCount => GetReadyCount(0);
        public int ReadyRubbleCount => GetReadyCount(1);
        public int ActiveLeaseCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _buckets.Count; i++)
                {
                    if (_buckets[i].Prefab != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        private int GetReadyCount(int index)
        {
            if (index < 0 || index >= _buckets.Count || !_buckets[index].Ready || _buckets[index].BaseMatrices == null)
            {
                return 0;
            }
            return _buckets[index].BaseMatrices.Length;
        }

        public void Init(
            List<Matrix4x4> cliffMatrices,
            List<Matrix4x4> rubbleMatrices,
            GameObject cliffsPlaceholder,
            GameObject rubblePlaceholder,
            string cliffLocation,
            string rubbleLocation)
        {
            ReleaseAll();
            _released = false;
            _generation++;
            _source = ArtViewFactory.ActiveSource;

            _buckets.Add(new Bucket
            {
                Location = cliffLocation,
                BaseMatrices = cliffMatrices != null && cliffMatrices.Count > 0 ? cliffMatrices.ToArray() : Array.Empty<Matrix4x4>(),
                PlaceholderGo = cliffsPlaceholder,
            });
            _buckets.Add(new Bucket
            {
                Location = rubbleLocation,
                BaseMatrices = rubbleMatrices != null && rubbleMatrices.Count > 0 ? rubbleMatrices.ToArray() : Array.Empty<Matrix4x4>(),
                PlaceholderGo = rubblePlaceholder,
            });

            int gen = _generation;
            for (int i = 0; i < _buckets.Count; i++)
            {
                if (_buckets[i].BaseMatrices.Length > 0)
                {
                    LoadBucketAsync(_buckets[i], _source, gen).Forget();
                }
            }
        }

        private async UniTaskVoid LoadBucketAsync(Bucket bucket, IArtAssetSource source, int gen)
        {
            GameObject prefab = null;
            try
            {
                prefab = await source.LoadPrefabAsync(bucket.Location);
            }
            catch (Exception)
            {
                prefab = null;
            }

            if (prefab == null)
            {
                return;
            }

            if (this == null || _released || gen != _generation || !PresentationArt.IsEnabled)
            {
                source.Release(prefab);
                return;
            }

            if (!ArtMeshParts.TryGetParts(bucket.Location, prefab, out ArtMeshParts parts, out _))
            {
                source.Release(prefab);
                return;
            }

            bucket.Prefab = prefab;
            bucket.Parts = parts;
            bucket.Ready = true;
            if (bucket.PlaceholderGo != null)
            {
                bucket.PlaceholderGo.SetActive(false);
            }
        }

        private void LateUpdate()
        {
            DrawNow();
        }

        public void DrawNow()
        {
            if (_released || !PresentationArt.IsEnabled || _buckets.Count == 0
                || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                return;
            }

            Matrix4x4 parentL2W = transform.localToWorldMatrix;
            for (int bi = 0; bi < _buckets.Count; bi++)
            {
                Bucket bucket = _buckets[bi];
                if (!bucket.Ready || bucket.Parts == null || bucket.BaseMatrices == null || bucket.BaseMatrices.Length == 0)
                {
                    continue;
                }

                int total = bucket.BaseMatrices.Length;
                ArtMeshPart[] parts = bucket.Parts.Parts;
                for (int pi = 0; pi < parts.Length; pi++)
                {
                    ArtMeshPart part = parts[pi];
                    if (part == null || part.Mesh == null || part.Materials == null || part.Materials.Length == 0)
                    {
                        continue;
                    }

                    int offset = 0;
                    while (offset < total)
                    {
                        int count = Math.Min(MaxBatchSize, total - offset);
                        for (int k = 0; k < count; k++)
                        {
                            _scratch[k] = parentL2W * (bucket.BaseMatrices[offset + k] * part.RootLocalMatrix);
                        }

                        int subMeshCount = Math.Min(part.Mesh.subMeshCount, part.Materials.Length);
                        for (int sm = 0; sm < subMeshCount; sm++)
                        {
                            Material mat = part.Materials[sm];
                            if (mat == null)
                            {
                                continue;
                            }

                            var rp = new RenderParams(mat)
                            {
                                shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On,
                                receiveShadows = true,
                            };
                            Graphics.RenderMeshInstanced(rp, part.Mesh, sm, _scratch, count);
                        }

                        offset += count;
                    }
                }
            }
        }

        public void ReleaseAll()
        {
            _generation++;
            _released = true;
            if (_source != null)
            {
                for (int i = 0; i < _buckets.Count; i++)
                {
                    Bucket bucket = _buckets[i];
                    if (bucket.Prefab != null)
                    {
                        _source.Release(bucket.Prefab);
                        bucket.Prefab = null;
                    }
                    bucket.Parts = null;
                    bucket.Ready = false;
                }
            }
            _buckets.Clear();
            _source = null;
        }

        private void OnDestroy()
        {
            ReleaseAll();
        }
    }

    /// <summary>合并出来的网格随对象一起释放（不留在内存里）。</summary>
    public sealed class SiteGenOwnedMesh : MonoBehaviour
    {
        public Mesh Mesh;

        private void OnDestroy()
        {
            if (Mesh != null)
            {
                UnityObjects.Release(Mesh);
                Mesh = null;
            }
        }
    }
}
