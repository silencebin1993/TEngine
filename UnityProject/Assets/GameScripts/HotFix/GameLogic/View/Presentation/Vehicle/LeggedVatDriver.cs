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

        /// <summary>重烘大步幅匀速直线 VAT v2 的精确理论无滑步物理步距（米/周期），与 LeggedVatPhaseMath 对齐。</summary>
        public static float DefaultStrideMetersPerCycle => LeggedVatPhaseMath.DefaultStrideMetersPerCycle;

        public static readonly int VatPhaseId = LeggedVatPhaseMath.VatPhaseId;
        public static readonly int VatSpeedId = LeggedVatPhaseMath.VatSpeedId;
        public static readonly int BaseColorId = LeggedVatPhaseMath.BaseColorId;

        private static readonly MaterialPropertyBlock SharedMpb = new MaterialPropertyBlock();

        private Renderer _renderer;
        private float _phase;
        private float _lastVatSpeed;
        private float _nominalWalkSpeed = DefaultNominalWalkSpeed;
        private float _strideMetersPerCycle = LeggedVatPhaseMath.DefaultStrideMetersPerCycle;
        private bool _usingMergedVat;
        private bool _phaseDirty;

        public Renderer TargetRenderer => _renderer;
        public float Phase => _phase;
        public float LastVatSpeed => _lastVatSpeed;
        public float StrideMetersPerCycle => _strideMetersPerCycle;
        public bool UsingMergedVat => _usingMergedVat;

        public static float DeterministicPhase(int instanceKey) => LeggedVatPhaseMath.DeterministicPhase(instanceKey);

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
            float nominalWalkSpeed = DefaultNominalWalkSpeed,
            float strideMetersPerCycle = -1f)
        {
            _renderer = targetRenderer;
            _phase = LeggedVatPhaseMath.WrapPhase01(phase);
            _lastVatSpeed = 0f;
            _usingMergedVat = usingMergedVat && targetRenderer != null;
            _nominalWalkSpeed = Mathf.Max(0.1f, nominalWalkSpeed);
            _strideMetersPerCycle = strideMetersPerCycle >= LeggedVatPhaseMath.MinStrideMetersPerCycle
                ? strideMetersPerCycle
                : LeggedVatPhaseMath.DefaultStrideMetersPerCycle;
            _phaseDirty = false;

            if (_usingMergedVat)
            {
                // 切入 Shader 位移锁相模式（_VatSpeed = 0f，p = frac(_VatPhase)，完全不依赖 _Time.y）
                LeggedVatPhaseMath.ApplyDrivenPhaseToRenderer(_renderer, SharedMpb, _phase);
            }
        }

        public void BindWithAssets(
            MeshFilter meshFilter,
            MeshRenderer meshRenderer,
            Mesh mergedMesh,
            Material[] sharedVatMaterials,
            float phase,
            float nominalWalkSpeed = DefaultNominalWalkSpeed,
            float strideMetersPerCycle = -1f)
        {
            bool applied = TryApplyMergedVatSetup(meshFilter, meshRenderer, mergedMesh, sharedVatMaterials, phase, 0f);
            Bind(applied ? meshRenderer : null, phase, applied, nominalWalkSpeed, strideMetersPerCycle);
        }

        public void BindWithAssets(
            MeshFilter meshFilter,
            MeshRenderer meshRenderer,
            Mesh mergedMesh,
            Material sharedVatMaterial,
            float phase,
            float nominalWalkSpeed = DefaultNominalWalkSpeed,
            float strideMetersPerCycle = -1f)
        {
            bool applied = TryApplyMergedVatSetup(meshFilter, meshRenderer, mergedMesh, sharedVatMaterial, phase, 0f);
            Bind(applied ? meshRenderer : null, phase, applied, nominalWalkSpeed, strideMetersPerCycle);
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

            _lastVatSpeed = 0f;
            if (dt <= 0f || Mathf.Abs(moveSpeed) <= StopSpeedEpsilon)
            {
                // 暂停或静止时严格冻结在当前相位，零跳帧、零弹回
                if (_phaseDirty)
                {
                    LeggedVatPhaseMath.ApplyDrivenPhaseToRenderer(_renderer, SharedMpb, _phase);
                    _phaseDirty = false;
                }
                return;
            }

            // 按真实有符号位移积分相位：前进递增、倒车反播，无 3.0 倍速截断
            float nextPhase = LeggedVatPhaseMath.AdvancePhaseBySpeed(_phase, moveSpeed, dt, _strideMetersPerCycle);
            if (!Mathf.Approximately(nextPhase, _phase) || _phaseDirty)
            {
                _phase = nextPhase;
                _phaseDirty = false;
                LeggedVatPhaseMath.ApplyDrivenPhaseToRenderer(_renderer, SharedMpb, _phase);
            }
        }

        public void Reset()
        {
            _lastVatSpeed = 0f;
            _phaseDirty = false;
            if (_usingMergedVat && _renderer != null)
            {
                // 保持当前相位冻结，绝不跳回初始帧
                LeggedVatPhaseMath.ApplyDrivenPhaseToRenderer(_renderer, SharedMpb, _phase);
            }
        }
    }
}
