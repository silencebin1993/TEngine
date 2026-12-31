using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 单个自然树种的多级 LOD + 独立低面阴影代理 + 生态冠幅契约。
    /// </summary>
    [Serializable]
    public struct TreeSpeciesVisualSlot
    {
        public string SpeciesId;
        public Mesh Lod0Mesh;
        public Mesh Lod1Mesh;
        public Mesh Lod2Mesh;
        public Mesh ShadowProxyMesh;
        [Tooltip("可选独立材质覆写；留空则使用 PlanetEcoPackV6.SharedTreeMaterial")]
        public Material FoliageMaterial;
        [Tooltip("标准成龄树冠幅半径(m)，用于 Yoda 自疏排斥与冠下抑草")]
        public float BaseCanopyRadiusM;
        [Tooltip("Beer-Lambert 冠层遮光系数（橡/松 ~0.94、柳 ~0.86、白桦 ~0.62）")]
        public float LightAttenuation;

        public Mesh PickRenderMesh(int lodTier)
        {
            if (lodTier <= 0) return Lod0Mesh != null ? Lod0Mesh : (Lod1Mesh != null ? Lod1Mesh : Lod2Mesh);
            if (lodTier == 1) return Lod1Mesh != null ? Lod1Mesh : (Lod0Mesh != null ? Lod0Mesh : Lod2Mesh);
            return Lod2Mesh != null ? Lod2Mesh : (Lod1Mesh != null ? Lod1Mesh : Lod0Mesh);
        }

        public Mesh PickShadowMesh()
        {
            return ShadowProxyMesh != null ? ShadowProxyMesh : (Lod2Mesh != null ? Lod2Mesh : Lod1Mesh);
        }
    }

    /// <summary>
    /// 二期后人类自然生态独立 3D 资产与材质打包资产（零侵入 PlanetArtPack / WorldPresenter）：
    /// 承载 4 树种多级 LOD + ShadowProxy、4 件内凹悬挑裸根断层、4 类真 3D 草海与不合群草、
    /// 4 件碎石/卵石散落簇、老林倒木/枯桩与默认 TerrainEcologyProfile。
    /// 任何缺失槽位均支持安全空降级，不报错、不品红。
    /// </summary>
    [CreateAssetMenu(fileName = "planet_earth_eco_pack", menuName = "BinGames/地形/星球二期生态资产包 (PlanetEcoPackV6)")]
    public sealed class PlanetEcoPackV6 : ScriptableObject
    {
        public const string DefaultAssetPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_eco_pack.asset";

        public string PlanetId = "earth";
        public int SchemaVersion = 1;

        [Header("默认生态规则与实时调参配置")]
        public TerrainEcologyProfile DefaultProfile;

        [Header("4 类温带自然树种（LOD0/1/2 + <=450 tris 阴影代理）")]
        [Tooltip("共享吉卜力球面软法线树冠材质（BinGames/Terrain/PlanetFoliageV6）")]
        public Material SharedTreeMaterial;
        public TreeSpeciesVisualSlot PrairieOak = new TreeSpeciesVisualSlot
        {
            SpeciesId = "prairie_oak",
            BaseCanopyRadiusM = 4.2f,
            LightAttenuation = 0.94f,
        };
        public TreeSpeciesVisualSlot SilverBirch = new TreeSpeciesVisualSlot
        {
            SpeciesId = "silver_birch",
            BaseCanopyRadiusM = 2.6f,
            LightAttenuation = 0.62f,
        };
        public TreeSpeciesVisualSlot RiparianWillow = new TreeSpeciesVisualSlot
        {
            SpeciesId = "riparian_willow",
            BaseCanopyRadiusM = 3.6f,
            LightAttenuation = 0.86f,
        };
        public TreeSpeciesVisualSlot UplandPine = new TreeSpeciesVisualSlot
        {
            SpeciesId = "upland_pine",
            BaseCanopyRadiusM = 3.1f,
            LightAttenuation = 0.92f,
        };

        [Header("多样树形与形态扩展（可选，对标图5；缺省安全降级）")]
        public TreeSpeciesVisualSlot TreeCanopyUmbrella = new TreeSpeciesVisualSlot
        {
            SpeciesId = "canopy_umbrella",
            BaseCanopyRadiusM = 5.2f,
            LightAttenuation = 0.90f,
        };
        public TreeSpeciesVisualSlot TreeSlenderTall = new TreeSpeciesVisualSlot
        {
            SpeciesId = "slender_tall",
            BaseCanopyRadiusM = 2.4f,
            LightAttenuation = 0.56f,
        };
        public TreeSpeciesVisualSlot TreeBlossom = new TreeSpeciesVisualSlot
        {
            SpeciesId = "blossom",
            BaseCanopyRadiusM = 3.8f,
            LightAttenuation = 0.72f,
        };
        public TreeSpeciesVisualSlot TreeHalfDead = new TreeSpeciesVisualSlot
        {
            SpeciesId = "half_dead",
            BaseCanopyRadiusM = 3.0f,
            LightAttenuation = 0.45f,
        };

        [Header("多态灌木、悬垂藤蔓、水生植物与风滚草（可选，缺省安全降级）")]
        public Mesh ShrubLush;
        public Mesh ShrubDry;
        public Mesh VineHanging;
        public Mesh WaterLilyPad;
        public Mesh AquaticSubmergedWeed;
        public Mesh AquaticTallReed;
        public Mesh AquaticCattail;
        public Mesh AmbientTumbleweed;

        [Header("场景内高面数硬朗棱角岩雪山峰套件（可选，缺省安全降级）")]
        public Mesh CragPeakA;
        public Mesh CragPeakB;
        public Mesh CragRidgeSpur;

        [Header("场景内多态复合山体岩块套件（5套差异化地质形态，缺省安全降级）")]
        public Mesh CragSteppedTerrace;
        public Mesh CragTiltedSlab;
        public Mesh CragTwinSpire;
        public Mesh CragErodedPillar;
        public Mesh CragFracturedButtress;

        [Header("老林 5%~10% 倒木 / 枯立木 / 残桩（可选，缺失安全跳过）")]
        public Material DeadwoodMaterial;
        public Mesh DeadSnagMesh;
        public Mesh FallenNurseLogMesh;
        public Mesh StumpMesh;

        [Header("4 件内凹悬挑裸根断层 3D 套件（BinGames/Terrain/PlanetCutbankV6）")]
        public Material CutbankMaterial;
        public Mesh CutbankStraight6mMesh;
        public Mesh CutbankCurveOut6mMesh;
        public Mesh CutbankEnd3mMesh;
        public Mesh CutbankSlumpFanMesh;

        [Header("视锥高密 4 类真 3D 草海（主草海 3 档 LOD + 3 类不合群草）")]
        public Material GrassSeaMaterial;
        [Tooltip("近景 Ring0 高精 5 段曲线草海（env_earth_prop_grass_meadow_lod0，缺省自动回退 MeadowGrassMesh）")]
        public Mesh MeadowGrassLod0Mesh;
        [Tooltip("中景 Ring1 均衡 3 段曲线草海（env_earth_prop_grass_meadow_lod1，缺省自动回退 MeadowGrassMesh）")]
        public Mesh MeadowGrassLod1Mesh;
        public Mesh MeadowGrassMesh;
        public Mesh WildWheatTallMesh;
        public Mesh RiparianSedgeMesh;
        public Mesh WildflowerHerbMesh;
        public Mesh DryScrubTuftMesh;

        [Header("草原裸斑重力碎石簇、河床分级鹅卵石簇与深埋母岩")]
        public Material SharedRockPropMaterial;
        public Mesh ScreeClusterAMesh;
        public Mesh ScreeClusterBMesh;
        public Mesh CobbleClusterCoarseMesh;
        public Mesh CobbleClusterFineMesh;
        public Mesh[] MotherBoulderMeshes = Array.Empty<Mesh>();

        [Header("路弯/桥头/坡缘故事引导点缀（ECO-R19，缺省安全降级）")]
        public Material SharedStoryPropMaterial;
        public Mesh StoryWoodFenceMesh;
        public Mesh StoryStoneWallMesh;
        public Mesh StorySignpostMesh;
        public Mesh StoryBridgeBollardMesh;

        public TreeSpeciesVisualSlot GetTreeSlot(int speciesIndex)
        {
            switch (speciesIndex)
            {
                case 0: return PrairieOak;
                case 1: return SilverBirch;
                case 2: return RiparianWillow;
                case 3: return UplandPine;
                case 4: return TreeCanopyUmbrella;
                case 5: return TreeSlenderTall;
                case 6: return TreeBlossom;
                case 7: return TreeHalfDead;
                default: return PrairieOak;
            }
        }
    }
}
