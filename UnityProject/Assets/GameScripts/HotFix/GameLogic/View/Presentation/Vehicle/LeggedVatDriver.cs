using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Vehicle
{
    /// <summary>
    /// 六足 VAT 实例化驱动器：绑定 4-Submesh 合并网格 mch_player_legged_vat_merged.asset 与 4 份共享 PBR VAT 材质
    /// （Submesh 0=机身 p_hull, 1=上腿 p_leg_upper, 2=下腿 p_leg_lower, 3=脚掌 p_leg_foot），
    /// 严禁克隆材质实例，仅通过 MaterialPropertyBlock 写入每实例 _VatPhase（错峰步态 0~1）与 _VatSpeed（联动 MoveSpeed）。
    /// 无合并网格或材质资产时安全回退，保持原预制体多部件可见而不报错或炸飞顶点。
    /// </summary>
    public sealed class LeggedVatDriver
    {
        public const string MergedMeshAssetPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_vat_merged.asset";
        public const string VatMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_material.mat";
        public const string VatLegUpperMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_leg_upper.mat";
        public const string VatLegLowerMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_leg_lower.mat";
        public const string VatLegFootMaterialAssetPath = "Assets/GameRes/Raw/Materials/Machine/mch_player_legged_vat_leg_foot.mat";

        public static readonly string[] VatMaterialAssetPaths =
        {
            VatMaterialAssetPath,
            VatLegUpperMaterialAssetPath,
            VatLegLowerMaterialAssetPath,
            VatLegFootMaterialAssetPath,
        };

        public const int ExpectedSubMeshCount = 4;
        public const int ExpectedVatControlVertexCount = 27174;
        public const int ExpectedVertexCount = ExpectedVatControlVertexCount;
        public const float DefaultNominalWalkSpeed = 1.6f;
        public const float StopSpeedEpsilon = 0.02f;

        public static readonly int VatPhaseId = Shader.PropertyToID("_VatPhase");
        public static readonly int VatSpeedId = Shader.PropertyToID("_VatSpeed");
        public static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        private static readonly MaterialPropertyBlock SharedMpb = new MaterialPropertyBlock();

        private Renderer _renderer;
        private float _phase;
        private float _lastVatSpeed;
        private float _nominalWalkSpeed = DefaultNominalWalkSpeed;
        private bool _usingMergedVat;

        public Renderer TargetRenderer => _renderer;
        public float Phase => _phase;
        public float LastVatSpeed => _lastVatSpeed;
        public bool UsingMergedVat => _usingMergedVat;

        public static float DeterministicPhase(int instanceKey)
        {
            unchecked
            {
                uint h = (uint)(instanceKey * 747796405 + 2891336453u);
                h = ((h >> ((int)((h >> 28) + 4))) ^ h) * 277803737u;
                h = (h >> 22) ^ h;
                return (h & 0xFFFFu) / 65536f;
            }
        }

        public static float ComputeSpeedScale(float moveSpeed, float nominalWalkSpeed = DefaultNominalWalkSpeed)
        {
            float absSpeed = Mathf.Abs(moveSpeed);
            if (absSpeed <= StopSpeedEpsilon)
            {
                return 0f;
            }

            float denom = Mathf.Max(0.1f, nominalWalkSpeed);
            return Mathf.Clamp(absSpeed / denom, 0.25f, 3.0f);
        }

        /// <summary>
        /// 仅通过 MaterialPropertyBlock 向渲染器写入每实例 VAT 参数，绝不触碰 renderer.material / renderer.materials。
        /// </summary>
        public static bool ApplyInstanceProps(Renderer renderer, float phase, float speed)
        {
            if (renderer == null)
            {
                return false;
            }

            float wrappedPhase = Mathf.Repeat(phase, 1f);
            float safeSpeed = Mathf.Abs(speed) <= StopSpeedEpsilon ? 0f : Mathf.Max(0f, speed);

            renderer.GetPropertyBlock(SharedMpb);
            SharedMpb.SetFloat(VatPhaseId, wrappedPhase);
            SharedMpb.SetFloat(VatSpeedId, safeSpeed);
            renderer.SetPropertyBlock(SharedMpb);
            return true;
        }

        public static bool ApplyInstanceProps(Renderer renderer, float phase, float speed, Color baseColor)
        {
            if (renderer == null)
            {
                return false;
            }

            float wrappedPhase = Mathf.Repeat(phase, 1f);
            float safeSpeed = Mathf.Abs(speed) <= StopSpeedEpsilon ? 0f : Mathf.Max(0f, speed);

            renderer.GetPropertyBlock(SharedMpb);
            SharedMpb.SetFloat(VatPhaseId, wrappedPhase);
            SharedMpb.SetFloat(VatSpeedId, safeSpeed);
            SharedMpb.SetColor(BaseColorId, baseColor);
            renderer.SetPropertyBlock(SharedMpb);
            return true;
        }

        /// <summary>
        /// 推荐入口：套用 4-Submesh 合并网格与 4 份共享 PBR VAT 材质（车身/上腿/下腿/脚掌各自对应原贴图，绝不克隆材质）。
        /// 校验 UV2 (TEXCOORD1) 控制点映射完整、顶点数 >= 27174 且子网与材质数量精确匹配，否则安全回退。
        /// </summary>
        public static bool TryApplyMergedVatSetup(
            MeshFilter meshFilter,
            MeshRenderer meshRenderer,
            Mesh mergedMesh,
            Material[] sharedVatMaterials,
            float initialPhase = 0f,
            float initialSpeed = 0f)
        {
            if (meshFilter == null || meshRenderer == null || mergedMesh == null
                || sharedVatMaterials == null || sharedVatMaterials.Length == 0)
            {
                return false;
            }

            if (mergedMesh.vertexCount < ExpectedVatControlVertexCount)
            {
                return false;
            }

            Vector2[] uv2 = mergedMesh.uv2;
            if (uv2 == null || uv2.Length != mergedMesh.vertexCount)
            {
                return false;
            }

            int subCount = mergedMesh.subMeshCount;
            if (subCount <= 0 || sharedVatMaterials.Length < subCount)
            {
                return false;
            }

            for (int i = 0; i < subCount; i++)
            {
                if (sharedVatMaterials[i] == null)
                {
                    return false;
                }
            }

            meshFilter.sharedMesh = mergedMesh;
            if (sharedVatMaterials.Length == subCount)
            {
                meshRenderer.sharedMaterials = sharedVatMaterials;
            }
            else
            {
                var exact = new Material[subCount];
                for (int i = 0; i < subCount; i++)
                {
                    exact[i] = sharedVatMaterials[i];
                }
                meshRenderer.sharedMaterials = exact;
            }

            return ApplyInstanceProps(meshRenderer, initialPhase, initialSpeed);
        }

        /// <summary>
        /// 单材质向后兼容入口（当仅传入 1 份材质或单子网网格时生效；对于 4-Submesh 网格请优先使用 Material[] 重载）。
        /// </summary>
        public static bool TryApplyMergedVatSetup(
            MeshFilter meshFilter,
            MeshRenderer meshRenderer,
            Mesh mergedMesh,
            Material sharedVatMaterial,
            float initialPhase = 0f,
            float initialSpeed = 0f)
        {
            if (meshFilter == null || meshRenderer == null || mergedMesh == null || sharedVatMaterial == null)
            {
                return false;
            }

            if (mergedMesh.vertexCount < ExpectedVatControlVertexCount)
            {
                return false;
            }

            Vector2[] uv2 = mergedMesh.uv2;
            if (uv2 == null || uv2.Length != mergedMesh.vertexCount)
            {
                return false;
            }

            int subCount = Mathf.Max(1, mergedMesh.subMeshCount);
            meshFilter.sharedMesh = mergedMesh;
            if (subCount == 1)
            {
                meshRenderer.sharedMaterial = sharedVatMaterial;
            }
            else
            {
                var mats = new Material[subCount];
                for (int i = 0; i < subCount; i++)
                {
                    mats[i] = sharedVatMaterial;
                }
                meshRenderer.sharedMaterials = mats;
            }

            return ApplyInstanceProps(meshRenderer, initialPhase, initialSpeed);
        }

        public void Bind(
            Renderer targetRenderer,
            float phase,
            bool usingMergedVat = true,
            float nominalWalkSpeed = DefaultNominalWalkSpeed)
        {
            _renderer = targetRenderer;
            _phase = Mathf.Repeat(phase, 1f);
            _lastVatSpeed = 0f;
            _usingMergedVat = usingMergedVat && targetRenderer != null;
            _nominalWalkSpeed = Mathf.Max(0.1f, nominalWalkSpeed);

            if (_usingMergedVat)
            {
                ApplyInstanceProps(_renderer, _phase, 0f);
            }
        }

        public void BindWithAssets(
            MeshFilter meshFilter,
            MeshRenderer meshRenderer,
            Mesh mergedMesh,
            Material[] sharedVatMaterials,
            float phase,
            float nominalWalkSpeed = DefaultNominalWalkSpeed)
        {
            bool applied = TryApplyMergedVatSetup(meshFilter, meshRenderer, mergedMesh, sharedVatMaterials, phase, 0f);
            Bind(applied ? meshRenderer : null, phase, applied, nominalWalkSpeed);
        }

        public void BindWithAssets(
            MeshFilter meshFilter,
            MeshRenderer meshRenderer,
            Mesh mergedMesh,
            Material sharedVatMaterial,
            float phase,
            float nominalWalkSpeed = DefaultNominalWalkSpeed)
        {
            bool applied = TryApplyMergedVatSetup(meshFilter, meshRenderer, mergedMesh, sharedVatMaterial, phase, 0f);
            Bind(applied ? meshRenderer : null, phase, applied, nominalWalkSpeed);
        }

        public void Update(float dt, in VehicleRigSignals signals)
        {
            Update(dt, signals.MoveSpeed);
        }

        public void Update(float dt, float moveSpeed)
        {
            if (!_usingMergedVat || _renderer == null)
            {
                _lastVatSpeed = 0f;
                return;
            }

            float targetVatSpeed = dt <= 0f ? 0f : ComputeSpeedScale(moveSpeed, _nominalWalkSpeed);
            if (!Mathf.Approximately(targetVatSpeed, _lastVatSpeed))
            {
                _lastVatSpeed = targetVatSpeed;
                ApplyInstanceProps(_renderer, _phase, targetVatSpeed);
            }
        }

        public void Reset()
        {
            _lastVatSpeed = 0f;
            if (_usingMergedVat && _renderer != null)
            {
                ApplyInstanceProps(_renderer, _phase, 0f);
            }
        }
    }
}
