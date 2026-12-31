using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 负责生成 256x16 BiomeTerrainLut（R=主切片 0..15 raw byte, G=副切片 0..15 raw byte, B=副层权重 0..255）
    /// 并上传 PlanetGroundV6 所需的全局线性调色板与防剧透开关。
    /// </summary>
    public sealed class TerrainV6PaletteBinder : IDisposable
    {
        private static readonly int PropControlTexArray = Shader.PropertyToID("_ControlTexArray");
        private static readonly int PropBlendTexArray = Shader.PropertyToID("_BlendTexArray");
        private static readonly int PropUseBlendArray = Shader.PropertyToID("_UseBlendArray");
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
        private static readonly int PropLiquidShallowColors = Shader.PropertyToID("_LiquidShallowColors");
        private static readonly int PropLiquidDeepColors = Shader.PropertyToID("_LiquidDeepColors");
        private static readonly int PropLiquidFoamColors = Shader.PropertyToID("_LiquidFoamColors");
        private static readonly int PropLiquidEmissionColors = Shader.PropertyToID("_LiquidEmissionColors");
        private static readonly int PropLiquidModeParams = Shader.PropertyToID("_LiquidModeParams");

        private readonly Vector4[] _whiteboxPalette = new Vector4[32];
        private readonly Vector4[] _biomeTints = new Vector4[16];
        private readonly Vector4[] _hazardTints = new Vector4[16];
        private readonly Vector4[] _liquidShallow = new Vector4[8];
        private readonly Vector4[] _liquidDeep = new Vector4[8];
        private readonly Vector4[] _liquidFoam = new Vector4[8];
        private readonly Vector4[] _liquidEmission = new Vector4[8];
        private readonly Vector4[] _liquidParams = new Vector4[8];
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
            BindToMaterials(groundMat, controlArray, null, theme, planetId, whiteTideRevealed, wetness, silenceDesat);
        }

        public void BindToMaterials(
            Material groundMat,
            Texture2DArray controlArray,
            Texture2DArray blendArray,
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
            Shader.SetGlobalVectorArray(PropLiquidShallowColors, _liquidShallow);
            Shader.SetGlobalVectorArray(PropLiquidDeepColors, _liquidDeep);
            Shader.SetGlobalVectorArray(PropLiquidFoamColors, _liquidFoam);
            Shader.SetGlobalVectorArray(PropLiquidEmissionColors, _liquidEmission);
            Shader.SetGlobalVectorArray(PropLiquidModeParams, _liquidParams);
            Shader.SetGlobalFloat(PropWhiteTideRevealed, whiteTideRevealed ? 1.0f : 0.0f);
            Shader.SetGlobalFloat(PropFogSoftGlobal, 1.0f);
            Shader.SetGlobalFloat(PropGlobalWetness, Mathf.Clamp01(wetness));
            Shader.SetGlobalFloat(PropGlobalSilenceDesat, Mathf.Clamp01(silenceDesat));

            if (groundMat == null) return;

            if (controlArray != null)
            {
                groundMat.SetTexture(PropControlTexArray, controlArray);
            }
            if (blendArray != null)
            {
                groundMat.SetTexture(PropBlendTexArray, blendArray);
                groundMat.SetFloat(PropUseBlendArray, 1.0f);
            }
            else
            {
                groundMat.SetFloat(PropUseBlendArray, 0.0f);
            }

            GroundSplatRuntimeData splat = theme != null ? theme.GroundSplat : default;
            Texture2D lut = splat.BiomeTerrainLut != null ? splat.BiomeTerrainLut : _defaultLut;
            groundMat.SetTexture(PropBiomeTerrainLut, lut);

            bool useArrays = theme != null &&
                             theme.Mode == TerrainVisualMode.Formal &&
                             splat.AlbedoHeightArray != null &&
                             splat.NormalSmoothAoArray != null;

            groundMat.SetFloat(PropUseTextureArrays, useArrays ? 1.0f : 0.0f);
            const float waterLevelY = -0.45f;
            groundMat.SetFloat(PropWaterLevelY, waterLevelY);
            if (splat.WaterMaterial != null && splat.WaterMaterial.HasProperty(PropWaterLevelY))
            {
                splat.WaterMaterial.SetFloat(PropWaterLevelY, waterLevelY);
            }
            Shader.SetGlobalFloat(PropWaterLevelY, waterLevelY);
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

        /// <summary>
        /// 构建地球默认 256x16 BiomeTerrainLut（严格 raw byte 0..15 编码，与 PlanetGroundV6.shader 逐位一致）：
        /// R = primarySlice (0..15), G = secondarySlice (0..15), B = secondaryBlendWeight (0..255), A = 128。
        /// 切片语义对齐 earth 16 层图集：
        /// 0干裂荒漠土 / 1风积沙纹 / 2碾压主干道 / 3废墟水泥板 / 4净化苔草 / 5红褐碎砾坡 / 6红褐砂岩崖壁 /
        /// 7焦土炭化 / 8金属矿 / 9稀土矿 / 10原油 / 11河床湿泥沙 / 12丛林腐殖土 / 13丛林低饱和苔草 / 14温带野草土 / 15青灰湿岩。
        /// </summary>
        private void BuildDefaultLut()
        {
            _defaultLut = new Texture2D(256, 16, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.None)
            {
                name = "TerrainV6_DefaultBiomeLut",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            var px = new Color32[256 * 16];
            for (int biome = 0; biome < 16; biome++)
            {
                bool isCity = biome == 1;
                bool isFoundry = biome == 2;
                bool isWetland = biome == 3;
                bool isHeatDeath = biome == 4;
                bool isWhiteTide = biome == 5;
                bool isWasteland = biome == 6;
                bool isOcean = biome == 7;
                bool isJungle = biome == 8;
                bool isTemperate = biome == 9;
                bool isPolar = biome == 10;
                bool isRedRock = biome == 11;

                for (int code = 0; code < 256; code++)
                {
                    byte pri = 0;
                    byte sec = 1;
                    byte blend = 115;

                    switch (code)
                    {
                        case 0: // buildable
                            if (isJungle)         { pri = 12; sec = 13; blend = 135; } // 丛林腐殖土 + 深绿苔草
                            else if (isTemperate) { pri = 14; sec = 13; blend = 100; } // 温带野草泥土 + 苔草
                            else if (isPolar)     { pri = 15; sec = 1;  blend = 90;  } // 极地冰原
                            else if (isRedRock)   { pri = 1;  sec = 5;  blend = 110; } // 风蚀红岩荒漠
                            else if (isWetland)   { pri = 11; sec = 17; blend = 120; } // 沉淀湖暗湿泥底 + 淤泥砂砾
                            else if (isCity)      { pri = 3;  sec = 2;  blend = 110; } // 破碎都市风化混凝土板 + 龟裂旧沥青
                            else if (isFoundry)   { pri = 7;  sec = 5;  blend = 125; } // 铸造前哨焦黑灰土 + 铁锈红褐碎砾
                            else if (isHeatDeath) { pri = 7;  sec = 2;  blend = 95;  } // 热寂数据城烧结焦黑碳化地表
                            else if (isWhiteTide) { pri = 7;  sec = 3;  blend = 90;  } // 白潮滩头黑曜焦土 + 瓷白碎壳（揭示后）
                            else if (isOcean)     { pri = 1;  sec = 11; blend = 95;  } // 外海陆架沙砾 + 湿泥
                            else if (isWasteland) { pri = 0;  sec = 1;  blend = 110; } // 荒原外延带干裂荒漠土 + 风积沙
                            else                  { pri = 0;  sec = 1;  blend = 105; } // 归还谷地保持不变
                            break;
                        case 1:  // water
                        case 11: // deep_water
                            pri = 11; sec = 11; blend = 0;
                            break;
                        case 2:  // oil
                            pri = 10; sec = 7; blend = 60;
                            break;
                        case 3:  // ore_metal
                            pri = 8; sec = 5; blend = 75;
                            break;
                        case 4:  // ore_rare
                            pri = 9; sec = 5; blend = 75;
                            break;
                        case 5:  // ruin
                            if (isJungle)         { pri = 3; sec = 13; blend = 130; } // 丛林废墟：水泥板缝长苔草
                            else if (isTemperate) { pri = 3; sec = 14; blend = 95;  }
                            else if (isCity)      { pri = 3; sec = 2;  blend = 115; } // 都市废墟：混凝土板 + 旧沥青碎裂街面
                            else if (isFoundry)   { pri = 5; sec = 7;  blend = 110; } // 铸造废墟：铁锈碎砾 + 焦黑灰土
                            else if (isHeatDeath) { pri = 7; sec = 3;  blend = 105; } // 热寂废墟：烧结焦黑碳化构件基座
                            else                  { pri = 3; sec = 1;  blend = 95;  } // 荒漠废墟：水泥板嵌风积沙
                            break;
                        case 6:  // cliff
                            pri = (byte)((isJungle || isWetland || isTemperate || isOcean) ? 15 : (isFoundry || isHeatDeath ? 7 : 6));
                            sec = pri;
                            blend = 0;
                            break;
                        case 7:  // scorched
                        case 10: // meltpit
                            pri = 7; sec = (byte)(isFoundry ? 5 : 0); blend = (byte)(isFoundry ? 85 : 40);
                            break;
                        case 8:  // glazed
                            pri = 7; sec = (byte)(isWhiteTide ? 15 : 9); blend = (byte)(isWhiteTide ? 65 : 70);
                            break;
                        case 9:  // frozen
                        case 18: // ice_bridge
                            pri = 15; sec = 11; blend = 60;
                            break;
                        case 12: // coast
                            if (isWetland) pri = 11;
                            else if (isOcean) pri = 1;
                            else pri = 1;
                            sec = 11;
                            blend = (byte)(isOcean ? 120 : 100);
                            break;
                        case 13: // acid_marsh
                            pri = (byte)(isWetland ? 17 : 12); sec = 11; blend = (byte)(isWetland ? 125 : 110);
                            break;
                        case 14: // low_cliff
                        case 17: // cover_wall
                            if (isJungle || isWetland || isOcean) { pri = 15; sec = (byte)(isJungle ? 13 : 11); blend = 85; }
                            else if (isCity)                      { pri = 3;  sec = 2;  blend = 90; }
                            else if (isFoundry || isHeatDeath)    { pri = 7;  sec = 5;  blend = 95; }
                            else                                  { pri = 5;  sec = 6;  blend = 95; }
                            break;
                        case 15: // ramp
                            if (isJungle)      { pri = 12; sec = 2; blend = 120; }
                            else if (isCity)   { pri = 3;  sec = 2; blend = 115; }
                            else if (isFoundry){ pri = 5;  sec = 7; blend = 115; }
                            else               { pri = 5;  sec = 2; blend = 120; }
                            break;
                        case 16: // road
                            if (isJungle)         { pri = 2; sec = 12; blend = 95; }
                            else if (isTemperate) { pri = 2; sec = 14; blend = 80; }
                            else if (isCity)      { pri = 2; sec = 3;  blend = 95; }
                            else if (isFoundry)   { pri = 2; sec = 7;  blend = 95; }
                            else                  { pri = 2; sec = 1;  blend = 75; }
                            break;
                        default:
                            pri = (byte)(code & 15);
                            sec = pri;
                            blend = 0;
                            break;
                    }

                    px[biome * 256 + code] = new Color32(pri, sec, blend, 128);
                }
            }
            _defaultLut.SetPixels32(px);
            _defaultLut.Apply(false, false);
        }

        private void PopulateEarthPalette()
        {
            // 低饱和明快写实大地色系（严守 地形饱和度 < 建筑 < 单位，对齐暖金明快日光）
            SetWb(0, 0.625f, 0.535f, 0.425f, 0.88f); // buildable 暖亮干裂荒漠土
            SetWb(1, 0.26f, 0.46f, 0.54f, 0.22f);    // water 河床蓝灰湿泥
            SetWb(2, 0.16f, 0.15f, 0.18f, 0.28f);    // oil
            SetWb(3, 0.72f, 0.54f, 0.36f, 0.52f);    // ore_metal 暖铜矿脉
            SetWb(4, 0.50f, 0.46f, 0.49f, 0.48f);    // ore_rare 柔和稀土岩脉（去刺眼黑紫）
            SetWb(5, 0.565f, 0.520f, 0.465f, 0.86f); // ruin 废墟混凝土板
            SetWb(6, 0.640f, 0.515f, 0.405f, 0.88f); // cliff 暖亮砂岩分层崖壁
            SetWb(7, 0.24f, 0.20f, 0.16f, 0.86f);    // scorched
            SetWb(8, 0.46f, 0.68f, 0.66f, 0.18f);    // glazed
            SetWb(9, 0.66f, 0.78f, 0.86f, 0.32f);    // frozen
            SetWb(10, 0.18f, 0.13f, 0.10f, 0.75f);   // meltpit
            SetWb(11, 0.14f, 0.30f, 0.44f, 0.16f);   // deep_water
            SetWb(12, 0.695f, 0.605f, 0.485f, 0.80f);// coast 暖金浅滩沙滩
            SetWb(13, 0.44f, 0.52f, 0.26f, 0.34f);   // acid_marsh
            SetWb(14, 0.600f, 0.495f, 0.395f, 0.85f);// low_cliff 暖砂岩低崖
            SetWb(15, 0.62f, 0.54f, 0.44f, 0.80f);   // ramp 台地缓坡
            SetWb(16, 0.525f, 0.515f, 0.495f, 0.72f);// road 风化浅冷灰旧公路
            SetWb(17, 0.54f, 0.52f, 0.49f, 0.72f);   // cover_wall 半高掩体
            SetWb(18, 0.68f, 0.84f, 0.92f, 0.24f);   // ice_bridge

            SetBiomeTint(0, 0.62f, 0.54f, 0.43f, 0.16f); // ReturnValley 归还谷地（暖亮黄沙土，保持原样）
            SetBiomeTint(1, 0.47f, 0.49f, 0.53f, 0.28f); // ShatteredCity 破碎都市（冷电灰蓝混凝土）
            SetBiomeTint(2, 0.52f, 0.39f, 0.32f, 0.28f); // FoundryOutpost 铸造前哨（暗褐铁锈重工）
            SetBiomeTint(3, 0.38f, 0.42f, 0.36f, 0.26f); // SedimentLake 沉淀湖（沉稳暗灰绿与矿物盐壳，避免过曝）
            SetBiomeTint(4, 0.28f, 0.26f, 0.25f, 0.30f); // HeatDeathDatacity 热寂数据城（中性焦黑炭灰 R>=G>=B，禁偏紫）
            SetBiomeTint(5, 0.84f, 0.85f, 0.86f, 0.40f); // WhiteTideBeachhead (仅第三幕揭示后生效，瓷白高对比)
            SetBiomeTint(6, 0.64f, 0.54f, 0.41f, 0.20f); // WastelandFringe 干旱暖砂荒原外延带
            SetBiomeTint(7, 0.33f, 0.46f, 0.55f, 0.24f); // OceanShelf 外海陆架（冷湿青灰海岩）
            SetBiomeTint(8, 0.35f, 0.43f, 0.30f, 0.28f); // OvergrownJungle 蔓生丛林（低饱和深湿腐殖绿）
            SetBiomeTint(9, 0.51f, 0.54f, 0.40f, 0.22f); // TemperateValley 温带大草原（明快自然草绿，保持原样）
            SetBiomeTint(10, 0.56f, 0.62f, 0.70f, 0.24f); // PolarIcefield 极地冰原（冷冽蓝白雪原，禁过曝）
            SetBiomeTint(11, 0.60f, 0.42f, 0.28f, 0.26f); // RedRockDesert 风蚀红岩荒漠（暖赭红砂岩）

            // 仅覆盖 mode 2/3/4/6；mode 0 (草原清水) 严守全零不介入材质自身属性
            SetLiquid(2, new Color(0.56f, 0.72f, 0.64f), new Color(0.16f, 0.40f, 0.28f), new Color(0.86f, 0.90f, 0.88f), new Color(0.03f, 0.08f, 0.04f), new Vector4(1.35f, 0.45f, 0.35f, 0.25f));
            SetLiquid(3, new Color(0.82f, 0.26f, 0.06f), new Color(0.16f, 0.05f, 0.04f), new Color(0.95f, 0.52f, 0.12f), new Color(0.92f, 0.24f, 0.04f), new Vector4(2.60f, 0.28f, 0.20f, 0.85f));
            SetLiquid(4, new Color(0.38f, 0.66f, 0.76f), new Color(0.10f, 0.28f, 0.44f), new Color(0.82f, 0.88f, 0.92f), new Color(0.06f, 0.16f, 0.24f), new Vector4(1.25f, 0.65f, 0.12f, 0.70f));
            SetLiquid(6, new Color(0.20f, 0.58f, 0.68f), new Color(0.06f, 0.22f, 0.32f), new Color(0.68f, 0.86f, 0.90f), new Color(0.06f, 0.24f, 0.32f), new Vector4(1.10f, 1.05f, 0.35f, 0.20f));
        }

        private void SetLiquid(int mode, Color shallow, Color deep, Color foam, Color emission, Vector4 param)
        {
            Color s = shallow.linear;
            Color d = deep.linear;
            Color f = foam.linear;
            Color e = emission.linear;
            _liquidShallow[mode] = new Vector4(s.r, s.g, s.b, 1f);
            _liquidDeep[mode] = new Vector4(d.r, d.g, d.b, 1f);
            _liquidFoam[mode] = new Vector4(f.r, f.g, f.b, 1f);
            _liquidEmission[mode] = new Vector4(e.r, e.g, e.b, 1f);
            _liquidParams[mode] = param;
        }

        private void PopulateVulcanPalette()
        {
            PopulateEarthPalette();
            SetWb(0, 0.28f, 0.25f, 0.24f, 0.84f);
            SetWb(6, 0.16f, 0.14f, 0.14f, 0.90f);
            SetWb(13, 0.68f, 0.26f, 0.12f, 0.28f);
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
