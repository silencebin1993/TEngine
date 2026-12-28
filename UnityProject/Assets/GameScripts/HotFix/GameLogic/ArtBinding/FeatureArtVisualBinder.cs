using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using TEngine;
using UnityEngine;

namespace GameLogic.ArtBinding
{
    /// <summary>story-005：纯加载工具函数，不持有任何 <see cref="GameLogic.Stage.CellStage.CellStageFlow"/>
    /// 状态。Mesh 来源固定走 Prefab：<see cref="GameModule.Resource"/> 的 <c>LoadAssetAsync&lt;GameObject&gt;</c>
    /// 拿到的是未实例化的 Prefab 资源引用，直接 <c>GetComponentInChildren&lt;MeshFilter&gt;().sharedMesh</c>
    /// 读取即可，不 Instantiate 进场景——这不是 resource-api.md 禁止的
    /// 「LoadAssetAsync&lt;GameObject&gt; + Instantiate」反模式（那条禁的是当 LoadGameObjectAsync 替代品
    /// 塞进场景；这里只读数据）。</summary>
    public static class FeatureArtVisualBinder
    {
        /// <summary>敌人 VisualId 族（16 条）。CellStageFlow.BuildVisuals()/ColorFor() 硬编码 switch 盘点得出，
        /// 供本文件运行时覆盖逻辑与 Editor FeatureArtSlotSync 共用同一份数据源，避免两处手抄表格走漂。</summary>
        public static readonly (int VisualId, string Key, string TitleZh)[] EnemyVisualFamilies =
        {
            (1, "vis_1", "浮游食团"),
            (2, "vis_2", "刺膜"),
            (3, "vis_3", "扫尾"),
            (4, "vis_4", "追猎"),
            (5, "vis_5", "噬菌"),
            (6, "vis_6", "硬壳"),
            (7, "vis_7", "导电"),
            (8, "vis_8", "腐败"),
            (9, "vis_9", "游隼"),
            (10, "vis_10", "毒棘"),
            (11, "vis_11", "菌丝"),
            (20, "vis_20", "残块"),
            (50, "vis_50", "精英·一级"),
            (51, "vis_51", "精英·二级"),
            (52, "vis_52", "精英·三级"),
            (90, "vis_90", "首领"),
        };

        /// <summary>召唤物真正生效的 VisualId。来源=CellStageFlow.BuildVisuals() 的 case 13/14/15，
        /// 若该 switch 改动这三个常量要同步改。</summary>
        public const int SummonSporeVisualId = 13;
        public const int SummonPhageVisualId = 14;
        public const int SummonMyceliumVisualId = 15;

        public readonly struct MeshLoadResult
        {
            public readonly bool Ok;
            public readonly Mesh Mesh;
            public readonly Material Material;
            /// <summary>相对白模单位球（半径 0.5）的缩放倍率。混元 FBX 网格数据常为 ~0.01
            /// 而 FileScale 的 ×100 只在 Transform 上、不会进 <see cref="Mesh.bounds"/>；
            /// Instanced 绘制只取 sharedMesh，必须用 ScaleMul 把可见尺寸拉回白模量级。</summary>
            public readonly float ScaleMul;

            public MeshLoadResult(bool ok, Mesh mesh, Material material, float scaleMul = 1f)
            {
                Ok = ok;
                Mesh = mesh;
                Material = material;
                ScaleMul = scaleMul;
            }
        }

        public readonly struct MaterialLoadResult
        {
            public readonly bool Ok;
            public readonly Material Material;

            public MaterialLoadResult(bool ok, Material material)
            {
                Ok = ok;
                Material = material;
            }
        }

        public readonly struct BlueprintLoadResult
        {
            public readonly bool Ok;
            public readonly FeatureArtPrefabBlueprint Blueprint;
            public readonly string Error;

            public BlueprintLoadResult(bool ok, FeatureArtPrefabBlueprint blueprint, string error = null)
            {
                Ok = ok;
                Blueprint = blueprint;
                Error = error;
            }
        }

        /// <summary>白模单位球半径（<see cref="BinGames.Sim.SimVisualLibrary"/> SphereUnit / BuildSphere），
        /// 用作绑定网格的目标半宽，使 <c>Radius * 2 * ScaleMul</c> 与现网体量一致。</summary>
        public const float UnitMeshRadius = 0.5f;

        /// <summary>加载 location 指向的资源，抽取可用于 Instanced 绘制的 Mesh。story-017：外形槽现在可绑
        /// Mesh / Prefab / FBX·OBJ Model 三种资产，location 本身不带类型标记，所以运行时仍按「先当
        /// GameObject 抽 MeshFilter.sharedMesh，失败或无 MeshFilter 再直接当 Mesh 加载」的顺序尝试，
        /// 两条路都失败才算绑定失效。材质：sharedMaterial 启用了 GPU Instancing 且着色器在白名单
        /// （内置 Standard / SimBioGlass / SimInstancedUnlit，见 <see cref="IsSimInstancedShader"/>）才带回。
        /// 本阶段绑定 Prefab 的 <c>_runtime.mat</c> 就是 Unity Standard + 整包 albedo/normal（权威
        /// HUNYUAN-3D §4.2），不带回就会丢掉整包贴图变纯色；未绑定槽仍走白模 BioGlass。
        /// 异常/两路皆空一律 Log.Error 一次并返回 Ok=false。成功时加载到的资源进 track。</summary>
        public static async UniTask<MeshLoadResult> TryLoadInstancedMesh(string location, List<UnityEngine.Object> track)
        {
            if (string.IsNullOrEmpty(location))
            {
                return new MeshLoadResult(false, null, null);
            }

            GameObject prefab = null;
            try
            {
                prefab = await GameModule.Resource.LoadAssetAsync<GameObject>(location);
            }
            catch (Exception e)
            {
                Log.Error($"[FeatureArtVisualBinder] 槽绑定资源（GameObject）加载失败（{location}）：{e.Message}，尝试按 Mesh 直载");
            }

            if (prefab != null)
            {
                MeshFilter filter = prefab.GetComponentInChildren<MeshFilter>(true);
                if (filter != null && filter.sharedMesh != null)
                {
                    track.Add(prefab);
                    Material material = ExtractInstancedMaterial(prefab);
                    float scaleMul = ComputeUnitScaleMul(filter.sharedMesh);
                    return new MeshLoadResult(true, filter.sharedMesh, material, scaleMul);
                }

                GameModule.Resource.UnloadAsset(prefab);
            }

            Mesh mesh;
            try
            {
                mesh = await GameModule.Resource.LoadAssetAsync<Mesh>(location);
            }
            catch (Exception e)
            {
                Log.Error($"[FeatureArtVisualBinder] 槽绑定资源（Mesh）加载失败（{location}）：{e.Message}，回退白模");
                return new MeshLoadResult(false, null, null);
            }

            if (mesh == null)
            {
                Log.Error($"[FeatureArtVisualBinder] 槽绑定资源加载失败（{location}）：GameObject/Mesh 均取不到，回退白模");
                return new MeshLoadResult(false, null, null);
            }

            track.Add(mesh);
            return new MeshLoadResult(true, mesh, null, ComputeUnitScaleMul(mesh));
        }

        /// <summary>从抽出 MeshFilter 的 Prefab/Model 上找同挂 MeshRenderer 的 Instanced 材质，规则见
        /// <see cref="TryLoadInstancedMesh"/> 顶部注释；纯 Mesh 直载路径没有材质来源，回 null。</summary>
        private static Material ExtractInstancedMaterial(GameObject prefab)
        {
            MeshRenderer renderer = prefab.GetComponentInChildren<MeshRenderer>(true);
            if (renderer != null && renderer.sharedMaterial != null
                && renderer.sharedMaterial.enableInstancing
                && IsSimInstancedShader(renderer.sharedMaterial.shader))
            {
                return renderer.sharedMaterial;
            }

            return null;
        }

        /// <summary>按网格 bounds 最大半轴换算到 <see cref="UnitMeshRadius"/>；退化网格回退 1。</summary>
        public static float ComputeUnitScaleMul(Mesh mesh)
        {
            if (mesh == null)
            {
                return 1f;
            }

            Vector3 extents = mesh.bounds.extents;
            float maxExtent = Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z));
            if (maxExtent < 1e-5f)
            {
                Log.Warning($"[FeatureArtVisualBinder] 网格 bounds 近零（{mesh.name}），ScaleMul 回退 1");
                return 1f;
            }

            return UnitMeshRadius / maxExtent;
        }

        /// <summary>Instanced 绘制可接受的着色器白名单。内置 <c>Standard</c> 在列：绑定 Prefab 的
        /// <c>_runtime.mat</c> 由 Baker 按材质阶段锁写成 Standard + 整包贴图（<c>Shader.Find("Standard")</c>
        /// + <c>enableInstancing</c>），不认它整包贴图就白丢。</summary>
        private static bool IsSimInstancedShader(Shader shader)
        {
            if (shader == null)
            {
                return false;
            }

            string name = shader.name;
            return (name == "Standard" && BinGames.Presentation.PresentationMaterials.IsBuiltIn) // PL-RP-02：URP 下 Standard 画成品红，转换前退回占位材质
                || name == "Universal Render Pipeline/Lit" // PL-RP-02：URP 下转换后的 _runtime.mat
                || name == "BinGames/UrpTrackScrollLit"
                || name == "BinGames/SimBioGlass"
                || name == "BinGames/SimInstancedUnlit";
        }

        /// <summary>加载独立材质覆盖槽。要求 <see cref="Material.enableInstancing"/> 为真，否则视为失败
        /// （Log.Error 一次，调用方保留原材质，不整体判绑定失败）。</summary>
        public static async UniTask<MaterialLoadResult> TryLoadMaterialOverride(string location, List<UnityEngine.Object> track)
        {
            if (string.IsNullOrEmpty(location))
            {
                return new MaterialLoadResult(false, null);
            }

            Material material;
            try
            {
                material = await GameModule.Resource.LoadAssetAsync<Material>(location);
            }
            catch (Exception e)
            {
                Log.Error($"[FeatureArtVisualBinder] 材质槽加载失败（{location}）：{e.Message}，回退原材质");
                return new MaterialLoadResult(false, null);
            }

            if (material == null)
            {
                Log.Error($"[FeatureArtVisualBinder] 材质槽加载失败（{location}）：返回 null，回退原材质");
                return new MaterialLoadResult(false, null);
            }

            if (!material.enableInstancing)
            {
                Log.Error($"[FeatureArtVisualBinder] 材质槽（{location}）未启用 GPU Instancing，回退原材质");
                GameModule.Resource.UnloadAsset(material);
                return new MaterialLoadResult(false, null);
            }

            track.Add(material);
            return new MaterialLoadResult(true, material);
        }

        /// <summary>加载多部件 Prefab 资源（不 Instantiate），调用 <see cref="FeatureArtPrefabBlueprint.FromPrefab"/>
        /// 解析部件/关节/挂点与校验材质着色器。失败时释放资源并记录一次 Log.Error，返回 Ok=false。</summary>
        public static async UniTask<BlueprintLoadResult> TryLoadPrefabBlueprintAsync(string location, List<UnityEngine.Object> track)
        {
            if (string.IsNullOrEmpty(location))
            {
                return new BlueprintLoadResult(false, null, "location 为空");
            }

            if (track == null)
            {
                const string trackErr = "track 列表为空，拒绝加载以防资源泄漏";
                Log.Error($"[FeatureArtVisualBinder] 蓝图资源加载失败（{location}）：{trackErr}");
                return new BlueprintLoadResult(false, null, trackErr);
            }

            GameObject prefab;
            try
            {
                prefab = await GameModule.Resource.LoadAssetAsync<GameObject>(location);
            }
            catch (Exception e)
            {
                Log.Error($"[FeatureArtVisualBinder] 蓝图资源加载异常（{location}）：{e.Message}");
                return new BlueprintLoadResult(false, null, e.Message);
            }

            if (prefab == null)
            {
                const string missingErr = "加载结果为 null";
                Log.Error($"[FeatureArtVisualBinder] 蓝图资源加载失败（{location}）：{missingErr}");
                return new BlueprintLoadResult(false, null, missingErr);
            }

            FeatureArtPrefabBlueprint blueprint =
                FeatureArtPrefabBlueprint.FromPrefab(location, prefab, IsSimInstancedShader, out string error);
            if (blueprint == null)
            {
                GameModule.Resource.UnloadAsset(prefab);
                Log.Error($"[FeatureArtVisualBinder] 蓝图校验失败（{location}）：{error}");
                return new BlueprintLoadResult(false, null, error);
            }

            track.Add(prefab);
            return new BlueprintLoadResult(true, blueprint);
        }

        /// <summary>按槽位 id 解析并加载多部件蓝图（未绑定槽静默返回 Ok=false 供调用方回退白模）。</summary>
        public static async UniTask<BlueprintLoadResult> TryResolveSlotBlueprintAsync(string slotId, List<UnityEngine.Object> track)
        {
            if (string.IsNullOrEmpty(slotId)
                || !FeatureArtResolver.TryGetSlot(slotId, out FeatureArtSlot slot)
                || string.IsNullOrEmpty(slot.location))
            {
                return new BlueprintLoadResult(false, null, $"槽位未绑定：{slotId}");
            }

            return await TryLoadPrefabBlueprintAsync(slot.location, track);
        }
    }
}
