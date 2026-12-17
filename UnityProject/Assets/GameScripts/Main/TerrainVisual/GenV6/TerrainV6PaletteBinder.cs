using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 负责生成 256x16 BiomeTerrainLut 并上传 PlanetGroundV6 所需的全局线性调色板与防剧透开关。
    /// </summary>
    public sealed class TerrainV6PaletteBinder : IDisposable
    {
        private static readonly int PropControlTexArray = Shader.PropertyToID("_ControlTexArray");
        private static readonly int PropBiomeTerrainLut = Shader.PropertyToID("_BiomeTerrainLut");
        private static readonly int PropSplatAlbedoArray = Shader.PropertyToID("_SplatAlbedoArray");
        private static readonly int PropSplatNormalArray = Shader.PropertyToID("_SplatNormalArray");
        private static readonly int PropUseTextureArrays = Shader.PropertyToID("_UseTextureArrays");
        private static readonly int PropWhiteboxPalette = Shader.PropertyToID("_WhiteboxPalette");
        private static readonly int PropBiomeTints = Shader.PropertyToID("_BiomeTints");
        private static readonly int PropBiomeHazardTints = Shader.PropertyToID("_BiomeHazardTints");
        private static readonly int PropWhiteTideRevealed = Shader.PropertyToID("_GlobalWhiteTideRevealed");
        private static readonly int PropFogSoftGlobal = Shader.PropertyToID("_FogSoftGlobal");
        private static readonly int PropGlobalWetness = Shader.PropertyToID("_GlobalWetness");
        private static readonly int PropGlobalSilenceDesat = Shader.PropertyToID("_GlobalSilenceDesaturation");
        private static readonly int PropDetailSoilTex = Shader.PropertyToID("_DetailSoilTex");
        private static readonly int PropDetailSoilNormal = Shader.PropertyToID("_DetailSoilNormal");
        private static readonly int PropDetailCliffTex = Shader.PropertyToID("_DetailCliffTex");
        private static readonly int PropUseLegacyDetailTex = Shader.PropertyToID("_UseLegacyDetailTex");
        private static readonly int PropWaterLevelY = Shader.PropertyToID("_WaterLevelY");

        private readonly Vector4[] _whiteboxPalette = new Vector4[32];
        private readonly Vector4[] _biomeTints = new Vector4[16];
        private readonly Vector4[] _hazardTints = new Vector4[16];
        private Texture2D _defaultLut;
        private bool _disposed;

        public Texture2D DefaultLut => _defaultLut;

        public TerrainV6PaletteBinder()
        {
            BuildDefaultLut();
            PopulateEarthPalette();
        }

        public void BindToMaterials(
            Material groundMat,
            Texture2DArray controlArray,
            ITerrainVisualTheme theme,
            string planetId,
            bool whiteTideRevealed,
            float wetness = 0f,
            float silenceDesat = 0f)
        {
            if (_disposed) return;

            bool isVulcan = string.Equals(planetId, "vulcan_forge", StringComparison.OrdinalIgnoreCase);
            if (isVulcan) PopulateVulcanPalette();
            else PopulateEarthPalette();

            if (theme != null)
            {
                for (byte b = 0; b < 16; b++)
                {
                    if (theme.TryResolveBiomeTint(b, out Color tint, out _))
                    {
                        Color lin = tint.linear;
                        _biomeTints[b] = new Vector4(lin.r, lin.g, lin.b, 0.25f);
                    }
                }
            }

            Shader.SetGlobalVectorArray(PropWhiteboxPalette, _whiteboxPalette);
            Shader.SetGlobalVectorArray(PropBiomeTints, _biomeTints);
            Shader.SetGlobalVectorArray(PropBiomeHazardTints, _hazardTints);
            Shader.SetGlobalFloat(PropWhiteTideRevealed, whiteTideRevealed ? 1.0f : 0.0f);
            Shader.SetGlobalFloat(PropFogSoftGlobal, 1.0f);
            Shader.SetGlobalFloat(PropGlobalWetness, Mathf.Clamp01(wetness));
            Shader.SetGlobalFloat(PropGlobalSilenceDesat, Mathf.Clamp01(silenceDesat));

            if (groundMat == null) return;

            if (controlArray != null)
            {
                groundMat.SetTexture(PropControlTexArray, controlArray);
            }

            GroundSplatRuntimeData splat = theme != null ? theme.GroundSplat : default;
            Texture2D lut = splat.BiomeTerrainLut != null ? splat.BiomeTerrainLut : _defaultLut;
            groundMat.SetTexture(PropBiomeTerrainLut, lut);

            bool useArrays = theme != null &&
                             theme.Mode == TerrainVisualMode.Formal &&
                             splat.AlbedoHeightArray != null &&
                             splat.NormalSmoothAoArray != null;

            groundMat.SetFloat(PropUseTextureArrays, useArrays ? 1.0f : 0.0f);
            groundMat.SetFloat(PropWaterLevelY, -0.52f);
            if (splat.AlbedoHeightArray != null) groundMat.SetTexture(PropSplatAlbedoArray, splat.AlbedoHeightArray);
            if (splat.NormalSmoothAoArray != null) groundMat.SetTexture(PropSplatNormalArray, splat.NormalSmoothAoArray);
        }

        /// <summary>为暂无 16 层 2DArray 的地面材质挂载现成地表/法线/岩壁细节图，显著提升质感。</summary>
        public void BindLegacyDetailTextures(Material groundMat, Texture soilTex, Texture soilNormal, Texture cliffTex)
        {
            if (_disposed || groundMat == null) return;
            bool hasAny = soilTex != null || cliffTex != null;
            if (soilTex != null) groundMat.SetTexture(PropDetailSoilTex, soilTex);
            if (soilNormal != null) groundMat.SetTexture(PropDetailSoilNormal, soilNormal);
            if (cliffTex != null) groundMat.SetTexture(PropDetailCliffTex, cliffTex);
            groundMat.SetFloat(PropUseLegacyDetailTex, hasAny ? 1.0f : 0.0f);
        }

        private void BuildDefaultLut()
        {
            _defaultLut = new Texture2D(256, 16, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.None)
            {
                name = "TerrainV6_DefaultBiomeLut",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            var px = new Color32[256 * 16];
            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 256; x++)
                {
                    byte primary = (byte)(Mathf.Min(15, x) * 16);
                    byte secondary = (byte)(Mathf.Min(15, (x + 1) & 15) * 16);
                    px[y * 256 + x] = new Color32(primary, secondary, 128, 128);
                }
            }
            _defaultLut.SetPixels32(px);
            _defaultLut.Apply(false, false);
        }

        private void PopulateEarthPalette()
        {
            // 按美术规则 06（TerrainCampaignProfile 暖废土大地色系）校准 URP Linear 光照下的明快高可读调色板
            SetWb(0, 0.62f, 0.55f, 0.45f, 0.86f);  // buildable 明亮暖废土黄褐土
            SetWb(1, 0.26f, 0.50f, 0.60f, 0.22f);  // water 河床蓝灰湿泥
            SetWb(2, 0.18f, 0.16f, 0.20f, 0.28f);  // oil
            SetWb(3, 0.76f, 0.56f, 0.36f, 0.52f);  // ore_metal 暖铜矿脉
            SetWb(4, 0.66f, 0.48f, 0.78f, 0.45f);  // ore_rare 紫晶稀土
            SetWb(5, 0.60f, 0.58f, 0.54f, 0.86f);  // ruin 废墟混凝土板
            SetWb(6, 0.58f, 0.56f, 0.52f, 0.86f);  // cliff 高山冷灰岩壁
            SetWb(7, 0.26f, 0.21f, 0.17f, 0.86f);  // scorched
            SetWb(8, 0.48f, 0.72f, 0.70f, 0.18f);  // glazed
            SetWb(9, 0.68f, 0.80f, 0.88f, 0.32f);  // frozen
            SetWb(10, 0.18f, 0.13f, 0.10f, 0.75f); // meltpit
            SetWb(11, 0.14f, 0.32f, 0.48f, 0.16f); // deep_water
            SetWb(12, 0.70f, 0.63f, 0.50f, 0.78f); // coast 浅暖沙河岸
            SetWb(13, 0.48f, 0.58f, 0.28f, 0.32f); // acid_marsh
            SetWb(14, 0.62f, 0.58f, 0.52f, 0.84f); // low_cliff 阶梯低崖
            SetWb(15, 0.66f, 0.60f, 0.51f, 0.78f); // ramp 台地缓坡
            SetWb(16, 0.50f, 0.52f, 0.56f, 0.66f); // road 清晰冷灰工业主干道
            SetWb(17, 0.54f, 0.57f, 0.61f, 0.68f); // cover_wall 半高掩体
            SetWb(18, 0.70f, 0.88f, 0.96f, 0.24f); // ice_bridge

            SetBiomeTint(0, 0.52f, 0.47f, 0.38f, 0.20f); // ReturnValley 归还谷地（温暖黄土）
            SetBiomeTint(1, 0.48f, 0.49f, 0.52f, 0.28f); // ShatteredCity 破碎都市（冷灰混凝土）
            SetBiomeTint(2, 0.54f, 0.44f, 0.38f, 0.28f); // FoundryOutpost 铸造前哨（铁锈红褐）
            SetBiomeTint(3, 0.40f, 0.50f, 0.46f, 0.26f); // SedimentLake 沉淀湖（湿润青灰）
            SetBiomeTint(4, 0.50f, 0.42f, 0.48f, 0.30f); // HeatDeathDatacity 热寂数据城（冷紫矿灰）
            SetBiomeTint(5, 0.78f, 0.77f, 0.74f, 0.42f); // WhiteTideBeachhead (仅揭示后生效)
            SetBiomeTint(6, 0.50f, 0.48f, 0.43f, 0.18f); // WastelandFringe
            SetBiomeTint(7, 0.32f, 0.45f, 0.54f, 0.24f); // OceanShelf
        }

        private void PopulateVulcanPalette()
        {
            PopulateEarthPalette();
            SetWb(0, 0.28f, 0.25f, 0.24f, 0.84f);  // basalt_flats
            SetWb(6, 0.16f, 0.14f, 0.14f, 0.90f);
            SetWb(13, 0.68f, 0.26f, 0.12f, 0.28f); // magma_trench
            SetBiomeTint(0, 0.30f, 0.27f, 0.25f, 0.35f);
            SetBiomeTint(1, 0.42f, 0.24f, 0.18f, 0.45f);
            SetBiomeTint(2, 0.34f, 0.35f, 0.39f, 0.35f);
            SetBiomeTint(3, 0.38f, 0.36f, 0.35f, 0.25f);
        }

        private void SetWb(int code, float r, float g, float b, float rough)
        {
            Color lin = new Color(r, g, b, 1f).linear;
            _whiteboxPalette[code] = new Vector4(lin.r, lin.g, lin.b, rough);
        }

        private void SetBiomeTint(int biomeId, float r, float g, float b, float weight)
        {
            Color lin = new Color(r, g, b, 1f).linear;
            _biomeTints[biomeId] = new Vector4(lin.r, lin.g, lin.b, weight);
            _hazardTints[biomeId] = new Vector4(lin.r * 0.85f, lin.g * 0.72f, lin.b * 0.55f, 0.4f);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_defaultLut != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_defaultLut);
                else UnityEngine.Object.DestroyImmediate(_defaultLut);
                _defaultLut = null;
            }
        }
    }
}
