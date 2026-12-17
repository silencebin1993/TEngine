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
            if (splat.AlbedoHeightArray != null) groundMat.SetTexture(PropSplatAlbedoArray, splat.AlbedoHeightArray);
            if (splat.NormalSmoothAoArray != null) groundMat.SetTexture(PropSplatNormalArray, splat.NormalSmoothAoArray);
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
            // 严守可读性宪法：地形低饱和低对比背景（线性空间）
            SetWb(0, 0.43f, 0.49f, 0.35f, 0.85f);  // buildable
            SetWb(1, 0.22f, 0.45f, 0.68f, 0.22f);  // water
            SetWb(2, 0.16f, 0.14f, 0.19f, 0.28f);  // oil
            SetWb(3, 0.54f, 0.39f, 0.26f, 0.55f);  // ore_metal
            SetWb(4, 0.48f, 0.33f, 0.58f, 0.48f);  // ore_rare
            SetWb(5, 0.44f, 0.44f, 0.41f, 0.88f);  // ruin (meltable)
            SetWb(6, 0.22f, 0.20f, 0.19f, 0.90f);  // cliff
            SetWb(7, 0.21f, 0.18f, 0.14f, 0.86f);  // scorched
            SetWb(8, 0.42f, 0.66f, 0.64f, 0.18f);  // glazed
            SetWb(9, 0.62f, 0.74f, 0.82f, 0.32f);  // frozen
            SetWb(10, 0.12f, 0.09f, 0.08f, 0.75f); // meltpit
            SetWb(11, 0.12f, 0.28f, 0.46f, 0.18f); // deep_water
            SetWb(12, 0.52f, 0.49f, 0.40f, 0.78f); // coast
            SetWb(13, 0.36f, 0.46f, 0.17f, 0.35f); // acid_marsh
            SetWb(14, 0.31f, 0.28f, 0.25f, 0.86f); // low_cliff
            SetWb(15, 0.49f, 0.45f, 0.40f, 0.78f); // ramp
            SetWb(16, 0.36f, 0.38f, 0.40f, 0.66f); // road
            SetWb(17, 0.38f, 0.41f, 0.45f, 0.68f); // cover_wall
            SetWb(18, 0.56f, 0.78f, 0.88f, 0.25f); // ice_bridge

            SetBiomeTint(0, 0.44f, 0.49f, 0.36f, 0.22f); // ReturnValley
            SetBiomeTint(1, 0.41f, 0.43f, 0.46f, 0.32f); // ShatteredCity
            SetBiomeTint(2, 0.46f, 0.38f, 0.34f, 0.32f); // FoundryOutpost
            SetBiomeTint(3, 0.36f, 0.46f, 0.44f, 0.30f); // SedimentLake
            SetBiomeTint(4, 0.44f, 0.36f, 0.42f, 0.34f); // HeatDeathDatacity
            SetBiomeTint(5, 0.76f, 0.75f, 0.72f, 0.45f); // WhiteTideBeachhead (仅揭示后生效)
            SetBiomeTint(6, 0.46f, 0.45f, 0.42f, 0.18f); // WastelandFringe
            SetBiomeTint(7, 0.24f, 0.38f, 0.48f, 0.25f); // OceanShelf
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
